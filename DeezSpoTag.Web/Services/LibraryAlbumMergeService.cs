using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Utils;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TagLib;
using IOFile = System.IO.File;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Manual, user-initiated merge of two editions of one album. The edition with the
/// longer official tracklist is suggested as the winner, but the user may override it.
/// Only files of one verified audio channel are eligible, so an Atmos edition is never
/// mixed into a stereo edition (or vice versa).
///
/// The service follows the same shape as ArtistAliasMergeService: it resolves rows and
/// files, moves files on disk, relocates the corresponding library DB rows in one
/// transaction, and returns the final paths so the caller can start a scoped
/// enhancement run. It never deletes a file: an overlapping track is reported and
/// left where it is unless the user explicitly asks to keep only the winner's copy.
/// </summary>
public sealed class LibraryAlbumMergeService
{
    public const string StereoChannel = "stereo";
    public const string AtmosChannel = "atmos";
    public const string KeepBothOverlaps = "keep-both";
    public const string SkipLoserOverlaps = "skip-loser";

    // Explicit, versioned operation phases. Never inferred solely from a timestamp.
    public const string PhasePlanned = "planned";
    public const string PhaseFilesInProgress = "files_in_progress";
    public const string PhaseIndexPending = "index_pending";
    public const string PhaseCommitted = "committed";
    public const string PhaseEnhancementPending = "enhancement_pending";
    public const string PhaseCompleted = "completed";
    public const string PhaseRecoveryRequired = "recovery_required";

    private static readonly string[] SidecarExtensions = [".lrc", ".ttml", ".txt"];
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LibraryRepository _repository;
    private readonly SpotifyArtistService _spotifyArtists;
    private readonly SpotifyPathfinderMetadataClient? _spotifyPathfinder;
    private readonly Func<string, CancellationToken, Task<List<SpotifyTrackSummary>?>>? _validatedTracklistLoader;
    private readonly AutoTagAliasEnhancementLauncher? _enhancementLauncher;
    private readonly AutoTagService? _autoTagService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<LibraryAlbumMergeService> _logger;
    private readonly string _connectionString;
    private readonly string _manifestDirectory;
    private readonly Func<long, CancellationToken, Task<IReadOnlyDictionary<string, int>>>? _officialCountsOverride;
    private readonly Action? _beforeFileWork;
    private readonly Action? _afterTagSave;
    private readonly Action? _afterAudioMove;
    private readonly Action? _afterMetadataTagFieldsSaved;
    private readonly Action? _beforeIndexCommit;
    private readonly Action? _afterIndexCommit;

    public LibraryAlbumMergeService(
        LibraryRepository repository,
        SpotifyArtistService spotifyArtists,
        SpotifyPathfinderMetadataClient spotifyPathfinder,
        AutoTagAliasEnhancementLauncher enhancementLauncher,
        AutoTagService autoTagService,
        IConfiguration configuration,
        ILogger<LibraryAlbumMergeService> logger)
        : this(repository, spotifyArtists, enhancementLauncher, configuration, logger, null, null,
            spotifyPathfinder: spotifyPathfinder, autoTagService: autoTagService)
    {
    }

    internal LibraryAlbumMergeService(
        LibraryRepository repository,
        SpotifyArtistService spotifyArtists,
        AutoTagAliasEnhancementLauncher? enhancementLauncher,
        IConfiguration configuration,
        ILogger<LibraryAlbumMergeService> logger,
        string? manifestDirectory,
        Func<long, CancellationToken, Task<IReadOnlyDictionary<string, int>>>? officialCountsOverride,
        Action? beforeFileWork = null,
        Action? afterTagSave = null,
        Action? afterAudioMove = null,
        Action? afterMetadataTagFieldsSaved = null,
        Action? beforeIndexCommit = null,
        Action? afterIndexCommit = null,
        SpotifyPathfinderMetadataClient? spotifyPathfinder = null,
        Func<string, CancellationToken, Task<List<SpotifyTrackSummary>?>>? validatedTracklistLoader = null,
        AutoTagService? autoTagService = null)
    {
        _repository = repository;
        _spotifyArtists = spotifyArtists;
        _spotifyPathfinder = spotifyPathfinder;
        _validatedTracklistLoader = validatedTracklistLoader;
        _enhancementLauncher = enhancementLauncher;
        _autoTagService = autoTagService;
        if (_autoTagService is not null)
        {
            _autoTagService.JobCompleted += OnEnhancementJobCompleted;
        }

        _configuration = configuration;
        _logger = logger;
        _officialCountsOverride = officialCountsOverride;
        _beforeFileWork = beforeFileWork;
        _afterTagSave = afterTagSave;
        _afterAudioMove = afterAudioMove;
        _afterMetadataTagFieldsSaved = afterMetadataTagFieldsSaved;
        _beforeIndexCommit = beforeIndexCommit;
        _afterIndexCommit = afterIndexCommit;
        _connectionString = SqliteConnectionStringResolver.Resolve(
            Environment.GetEnvironmentVariable("LIBRARY_DB") ?? configuration.GetConnectionString("Library"),
            "deezspotag.db")
            ?? string.Empty;
        _manifestDirectory = string.IsNullOrWhiteSpace(manifestDirectory)
            ? ResolveManifestDirectory(_connectionString)
            : manifestDirectory;
    }

    // ---------------------------------------------------------------------
    // Public contracts
    // ---------------------------------------------------------------------

    public sealed record AlbumEditionOption(
        long AlbumId,
        string Title,
        int LocalTrackCount,
        int LocalStereoTrackCount,
        int LocalAtmosTrackCount,
        int? OfficialTrackCount,
        bool HasStereo,
        bool HasAtmos,
        string CoreTitle,
        string EditionSignature,
        IReadOnlyList<string> LocalFolders);

    public sealed record AlbumEditionPair(
        long FirstAlbumId,
        long SecondAlbumId,
        long? RecommendedWinnerAlbumId,
        string RecommendationReason);

    public sealed record AlbumMergeOptions(
        IReadOnlyList<AlbumEditionOption> Albums,
        IReadOnlyList<AlbumEditionPair> SuggestedPairs);

    public sealed record AlbumMergeRequest(
        long ArtistId,
        long WinnerAlbumId,
        long SourceAlbumId,
        string Channel,
        string OverlapPolicy = KeepBothOverlaps,
        long? FolderId = null);

    public sealed record AlbumMergeMove(
        long TrackId,
        string Title,
        int? Disc,
        int? TrackNo,
        int? AssignedTrackNo,
        long? AudioFileId,
        string SourcePath,
        string DestinationPath,
        IReadOnlyList<string> SidecarMoves);

    public sealed record AlbumMergeOverlap(
        long TrackId,
        string Title,
        string WinnerPath,
        string SourcePath,
        string Resolution);

    public sealed record AlbumMergeExclusion(string Path, string Reason);

    /// <summary>
    /// One aligned source->kept row for the two-column review. Paths are reduced to readable
    /// names so no absolute path clutters the normal preview; technical paths stay in the
    /// existing move/exclusion diagnostics.
    /// </summary>
    public sealed record AlbumMergeComparison(
        string SourceTitle,
        string KeptTitle,
        int? SourceDisc,
        int? SourceTrackNo,
        int? KeptDisc,
        int? KeptTrackNo,
        string SourceFileLabel,
        string KeptFileLabel,
        string SourceAlbum,
        string KeptAlbum,
        string SourceArtist,
        string KeptArtist,
        string SourceAlbumIds,
        string KeptAlbumIds,
        string SourceRelease,
        string KeptRelease,
        string SourceTotals,
        string KeptTotals,
        string SourceArtwork,
        string KeptArtwork,
        string IntendedFolder,
        string IntendedFilename,
        string? Evidence = null);

    public sealed record AlbumMergePreview(
        long ArtistId,
        long WinnerAlbumId,
        long SourceAlbumId,
        string Channel,
        string WinnerTitle,
        string SourceTitle,
        int? WinnerOfficialTrackCount,
        int? SourceOfficialTrackCount,
        bool WinnerOverridden,
        IReadOnlyList<AlbumMergeMove> Moves,
        IReadOnlyList<AlbumMergeOverlap> Overlaps,
        IReadOnlyList<AlbumMergeExclusion> Exclusions,
        IReadOnlyList<string> Blockers,
        string Fingerprint,
        bool CanApply,
        IReadOnlyList<AlbumMergeComparison> Comparisons,
        IReadOnlyList<string> UnverifiedRecordings);

    public sealed record AlbumMergeApplyResult(
        string OperationId,
        bool MigrationCompleted,
        int FilesMoved,
        int SidecarsMoved,
        int TracksReassigned,
        IReadOnlyList<string> AffectedFilePaths,
        IReadOnlyList<string> EnhancementJobIds,
        IReadOnlyList<string> Errors,
        bool EnhancementSubmitted,
        bool CanRetryEnhancement,
        string Phase = PhaseCompleted,
        bool Recoverable = false)
    {
        public string Status => string.Equals(Phase, PhaseRecoveryRequired, StringComparison.Ordinal)
            ? "recovery_required"
            : !MigrationCompleted
                ? "failed"
                : !EnhancementSubmitted
                    ? "migration_completed"
                    : string.Equals(Phase, PhaseEnhancementPending, StringComparison.Ordinal)
                        ? "enhancement_pending"
                        : "completed";
    }

    private sealed record AlbumLoad(
        DeezSpoTag.Services.Library.AlbumDetailDto Album,
        IReadOnlyDictionary<long, TrackDto> Tracks,
        IReadOnlyDictionary<long, IReadOnlyList<AlbumTrackAudioInfoDto>> EligibleFiles,
        IReadOnlyDictionary<long, IReadOnlyList<AlbumTrackAudioInfoDto>> OtherChannelFiles,
        IReadOnlyDictionary<long, TrackSourceLinksDto> Links,
        IReadOnlyDictionary<long, string> IsrcByTrack);

    private sealed record ManifestSidecar(
        string SourcePath,
        string DestinationPath,
        bool Completed = false,
        string SourceHash = "");

    private sealed record ManifestMove(
        long TrackId,
        long? AudioFileId,
        string OldPath,
        string NewPath,
        IReadOnlyList<string> SidecarMoves,
        bool Completed,
        long OwningFolderId = 0,
        string RelativePath = "",
        int? AssignedTrackNo = null,
        int? Disc = null,
        string AlbumTitle = "",
        string AlbumArtist = "",
        string OriginalAlbum = "",
        string? OriginalAlbumArtist = null,
        int? OriginalTrackNo = null,
        int? OriginalDisc = null,
        string SourceEvidence = "",
        IReadOnlyList<ManifestSidecar>? SidecarPairs = null,
        string State = PhasePlanned,
        // Content evidence captured after tag save but before the disk move. A destination
        // merely existing (or having the same name) is never proof it is this recording.
        string EvidenceAfterTag = "",
        // Physical before-image from the real file, not from indexed tag columns.
        string PhysicalAlbum = "",
        IReadOnlyList<string>? PhysicalAlbumArtists = null,
        int PhysicalTrack = 0,
        int PhysicalDisc = 0,
        bool PhysicalSnapshotCaptured = false,
        // Expected indexed state for conditional updates in the short DB transaction.
        string ExpectedAudioPath = "",
        string ExpectedRelativePath = "",
        long ExpectedFolderId = 0,
        long ExpectedSourceAlbumId = 0,
        string ExpectedTagAlbum = "",
        string? ExpectedTagAlbumArtist = null,
        int? ExpectedTrackNo = null,
        int? ExpectedDisc = null,
        IReadOnlyList<long>? ExpectedAudioFileIds = null,
        int TrackTotal = 0,
        int DiscTotal = 0,
        IReadOnlyDictionary<string, string>? PhysicalIdentityBefore = null,
        int? PhysicalTrackTotal = null,
        int? PhysicalDiscTotal = null,
        string PhysicalPicturesBefore = "[]",
        string PhysicalReleaseDate = "",
        string PhysicalArtists = "",
        bool MetadataOnly = false,
        bool SplitMembership = false,
        long? EffectiveTrackId = null);

    private sealed record MergeManifest(
        string OperationId,
        long ArtistId,
        long WinnerAlbumId,
        long SourceAlbumId,
        string Channel,
        string WinnerTitle,
        string WinnerArtist,
        string Fingerprint,
        DateTimeOffset CreatedUtc,
        DateTimeOffset? CompletedUtc,
        IReadOnlyList<ManifestMove> Moves,
        IReadOnlyList<string> AffectedFilePaths,
        IReadOnlyList<string> EnhancementJobIds,
        IReadOnlyList<string> Errors,
        int Version = 1,
        string Phase = "",
        bool IndexCommitted = false,
        bool Recoverable = false,
        string OverlapPolicy = "",
        IReadOnlyDictionary<string, string>? AlbumIds = null,
        IReadOnlyList<ManifestMove>? WinnerMetadataMoves = null,
        long? FolderId = null,
        // Reviewed final destinations. Completion requires the real files to be here,
        // not merely that an enhancement job was submitted.
        IReadOnlyList<string>? FinalPaths = null)
    {
        public bool MigrationCompleted => (IndexCommitted || CompletedUtc.HasValue)
            && !Moves.Any(IsUnresolvedAction)
            && !(WinnerMetadataMoves ?? Array.Empty<ManifestMove>()).Any(IsUnresolvedAction);
    }

    private sealed record PlannedSidecar(string SourcePath, string DestinationPath, string SourceHash);

    private sealed record PlannedMove(
        long TrackId,
        string Title,
        long? AudioFileId,
        string SourcePath,
        string DestinationPath,
        long OwningFolderId,
        string RelativePath,
        int? AssignedTrackNo,
        int? Disc,
        string AlbumTitle,
        string AlbumArtist,
        string OriginalAlbum,
        string? OriginalAlbumArtist,
        int? OriginalTrackNo,
        int? OriginalDisc,
        string SourceEvidence,
        IReadOnlyList<PlannedSidecar> Sidecars,
        string PhysicalAlbum,
        IReadOnlyList<string> PhysicalAlbumArtists,
        int PhysicalTrack,
        int PhysicalDisc,
        bool PhysicalSnapshotCaptured,
        string ExpectedAudioPath,
        string ExpectedRelativePath,
        long ExpectedFolderId,
        long ExpectedSourceAlbumId,
        string ExpectedTagAlbum,
        string? ExpectedTagAlbumArtist,
        int? ExpectedTrackNo,
        int? ExpectedDisc,
        IReadOnlyList<long> ExpectedAudioFileIds,
        string EvidenceAfterTag,
        int TrackTotal = 0,
        int DiscTotal = 0,
        IReadOnlyDictionary<string, string>? PhysicalIdentityBefore = null,
        int? PhysicalTrackTotal = null,
        int? PhysicalDiscTotal = null,
        string PhysicalPicturesBefore = "[]",
        string PhysicalReleaseDate = "",
        string PhysicalArtists = "",
        bool MetadataOnly = false,
        bool SplitMembership = false);

    private sealed record MergePlan(
        IReadOnlyList<PlannedMove> Moves,
        IReadOnlyList<AlbumMergeOverlap> Overlaps,
        IReadOnlyList<AlbumMergeExclusion> Exclusions,
        IReadOnlyList<string> Blockers,
        string Channel,
        string OverlapPolicy,
        string WinnerTitle,
        string SourceTitle,
        string WinnerArtist,
        int? WinnerOfficialTrackCount,
        int? SourceOfficialTrackCount,
        bool WinnerOverridden,
        string RowStateEvidence,
        IReadOnlyDictionary<string, string> AlbumIds,
        IReadOnlyList<PlannedMove>? WinnerMetadataMoves = null,
        long? FolderId = null,
        IReadOnlyList<AlbumMergeComparison>? Comparisons = null,
        IReadOnlyList<string>? UnverifiedRecordings = null);

    // ---------------------------------------------------------------------
    // Options and preview
    // ---------------------------------------------------------------------

    public async Task<AlbumMergeOptions> GetOptionsAsync(
        long artistId, long? folderId, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var albums = await _repository.GetArtistAlbumsAsync(artistId, folderId, cancellationToken);
        var official = await LoadOfficialCountsAsync(artistId, cancellationToken);
        var options = albums.Select(album => new AlbumEditionOption(
                album.Id,
                album.Title,
                album.LocalTrackCount,
                album.LocalStereoTrackCount,
                album.LocalAtmosTrackCount,
                official.TryGetValue(NormalizeTitleKey(album.Title), out var count) ? count : null,
                album.HasStereoVariant,
                album.HasAtmosVariant,
                AlbumTitleNormalizer.CoreTitle(album.Title),
                AlbumTitleNormalizer.EditionSignature(album.Title),
                album.LocalFolders))
            .Where(album => album.LocalStereoTrackCount > 0 || album.LocalAtmosTrackCount > 0)
            .ToList();

        var pairs = new List<AlbumEditionPair>();
        for (var first = 0; first < options.Count; first++)
        {
            for (var second = first + 1; second < options.Count; second++)
            {
                var left = options[first];
                var right = options[second];
                if (!AreLikelyEditions(left.CoreTitle, right.CoreTitle))
                {
                    continue;
                }

                var (winner, reason) = RecommendWinner(left, right);
                pairs.Add(new AlbumEditionPair(left.AlbumId, right.AlbumId, winner, reason));
            }
        }

        return new AlbumMergeOptions(options, pairs);
    }

    public async Task<AlbumMergePreview> BuildPreviewAsync(
        AlbumMergeRequest request, CancellationToken cancellationToken)
    {
        var plan = await BuildPlanAsync(request, cancellationToken);
        return new AlbumMergePreview(
            request.ArtistId,
            request.WinnerAlbumId,
            request.SourceAlbumId,
            plan.Channel,
            plan.WinnerTitle,
            plan.SourceTitle,
            plan.WinnerOfficialTrackCount,
            plan.SourceOfficialTrackCount,
            plan.WinnerOverridden,
            plan.Moves.Select(move => new AlbumMergeMove(
                move.TrackId,
                move.Title,
                move.Disc,
                move.OriginalTrackNo,
                move.AssignedTrackNo,
                move.AudioFileId,
                move.SourcePath,
                move.DestinationPath,
                move.Sidecars.Select(sidecar => sidecar.DestinationPath).ToList()))
                .ToList(),
            plan.Overlaps,
            plan.Exclusions,
            plan.Blockers,
            ComputeFingerprint(request, plan),
            plan.Blockers.Count == 0,
            plan.Comparisons ?? Array.Empty<AlbumMergeComparison>(),
            plan.UnverifiedRecordings ?? Array.Empty<string>());
    }

    private static string FormatAlbumIds(IReadOnlyDictionary<string, string> ids)
        => ids.Count == 0
            ? "None"
            : string.Join(", ", ids.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}: {pair.Value}"));

    private static string DescribePictures(string picturesBefore)
    {
        try
        {
            var pictures = JsonSerializer.Deserialize<List<PhysicalPictureBefore>>(
                string.IsNullOrWhiteSpace(picturesBefore) ? "[]" : picturesBefore, PictureJsonOptions)
                ?? new List<PhysicalPictureBefore>();
            return pictures.Count == 0
                ? "None"
                : $"{pictures.Count} embedded ({string.Join(", ", pictures.Select(picture => picture.Mime))})";
        }
        catch (JsonException)
        {
            return "Unknown";
        }
    }

    private static (IReadOnlyList<AlbumMergeComparison> Comparisons, IReadOnlyList<string> Unverified)
        BuildComparisons(
            IReadOnlyList<PlannedMove> moves,
            AlbumLoad winner,
            AlbumLoad source,
            IReadOnlyDictionary<string, string> winnerAlbumIds,
            IReadOnlyDictionary<string, string> sourceAlbumIds,
            IReadOnlyDictionary<string, (long TrackId, string Path)> winnerByIdentity,
            int? winnerOfficial,
            int? sourceOfficial)
    {
        var comparisons = new List<AlbumMergeComparison>();
        var unverified = new List<string>();
        var winnerReleaseDate = winner.EligibleFiles.Values.SelectMany(files => files)
            .Where(file => !string.IsNullOrWhiteSpace(file.FilePath) && IOFile.Exists(file.FilePath))
            .Select(file => CapturePhysicalTags(file.FilePath!, winnerAlbumIds).ReleaseDate)
            .FirstOrDefault(date => !string.IsNullOrWhiteSpace(date)) ?? string.Empty;
        var keptCover = string.IsNullOrWhiteSpace(winner.Album.PreferredCoverPath)
            ? "Kept edition cover"
            : Path.GetFileName(winner.Album.PreferredCoverPath!);

        foreach (var move in moves)
        {
            if (!source.Tracks.TryGetValue(move.TrackId, out var sourceTrack))
            {
                continue;
            }

            var identity = BuildIdentityKey(
                sourceTrack,
                source.Links.GetValueOrDefault(move.TrackId),
                source.IsrcByTrack.GetValueOrDefault(move.TrackId));
            string keptTitle = sourceTrack.Title;
            if (identity != null && winnerByIdentity.TryGetValue(identity, out var winnerMatch)
                && winner.Tracks.TryGetValue(winnerMatch.TrackId, out var matchedTrack))
            {
                keptTitle = matchedTrack.Title;
            }
            else
            {
                // A source recording with no validated kept-edition match has no justified
                // target slot from provider evidence; disclose it instead of claiming accuracy.
                unverified.Add(sourceTrack.Title);
            }

            var intendedFolder = Path.GetFileName(Path.GetDirectoryName(move.DestinationPath) ?? string.Empty);
            comparisons.Add(new AlbumMergeComparison(
                sourceTrack.Title,
                keptTitle,
                move.OriginalDisc ?? sourceTrack.Disc,
                move.OriginalTrackNo ?? sourceTrack.TrackNo,
                move.Disc,
                move.AssignedTrackNo,
                Path.GetFileName(move.SourcePath),
                Path.GetFileName(move.DestinationPath),
                string.IsNullOrWhiteSpace(move.PhysicalAlbum) ? source.Album.Title : move.PhysicalAlbum,
                move.AlbumTitle,
                move.PhysicalArtists,
                move.AlbumArtist,
                FormatAlbumIds(sourceAlbumIds),
                FormatAlbumIds(winnerAlbumIds),
                move.PhysicalReleaseDate,
                winnerReleaseDate,
                $"tracks {move.PhysicalTrackTotal}, discs {move.PhysicalDiscTotal}",
                $"tracks {move.TrackTotal}, discs {move.DiscTotal}",
                DescribePictures(move.PhysicalPicturesBefore),
                keptCover,
                intendedFolder,
                Path.GetFileName(move.DestinationPath)));
        }

        return (comparisons, unverified);
    }

    /// <summary>
    /// Builds one deterministic plan consumed by preview, fingerprint, apply and recovery.
    /// The caller holds the mutation lock when the plan is used for a mutation.
    /// </summary>
    private async Task<MergePlan> BuildPlanAsync(
        AlbumMergeRequest request, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        NormalizeRequest(request, out var channel, out var overlapPolicy);
        if (request.WinnerAlbumId == request.SourceAlbumId)
        {
            throw new InvalidOperationException("Choose two different album editions to merge.");
        }

        var winnerAlbum = await _repository.GetAlbumAsync(request.WinnerAlbumId, cancellationToken)
            ?? throw new InvalidOperationException("The preferred album edition was not found.");
        var sourceAlbum = await _repository.GetAlbumAsync(request.SourceAlbumId, cancellationToken)
            ?? throw new InvalidOperationException("The source album edition was not found.");
        if (winnerAlbum.ArtistId != sourceAlbum.ArtistId || winnerAlbum.ArtistId != request.ArtistId)
        {
            throw new InvalidOperationException("Both editions must belong to this artist.");
        }

        var artist = await _repository.GetArtistAsync(request.ArtistId, cancellationToken);
        var artistName = artist?.Name ?? string.Empty;
        var official = await LoadOfficialCountsAsync(request.ArtistId, cancellationToken);
        official.TryGetValue(NormalizeTitleKey(winnerAlbum.Title), out var winnerOfficial);
        official.TryGetValue(NormalizeTitleKey(sourceAlbum.Title), out var sourceOfficial);
        var winnerOverridden = RecommendWinnerIndex(winnerOfficial, sourceOfficial) == -1;

        var enabledFolders = (await _repository.GetFoldersAsync(cancellationToken))
            .Where(folder => folder.Enabled && !string.IsNullOrWhiteSpace(folder.RootPath))
            .ToList();
        var winner = await LoadAlbumAsync(winnerAlbum.Id, channel, enabledFolders, cancellationToken);
        var source = await LoadAlbumAsync(sourceAlbum.Id, channel, enabledFolders, cancellationToken);

        var allFolders = enabledFolders;
        var allFiles = winner.EligibleFiles.Values.Concat(winner.OtherChannelFiles.Values)
            .Concat(source.EligibleFiles.Values).Concat(source.OtherChannelFiles.Values).SelectMany(files => files).ToList();
        var sourceFolders = source.EligibleFiles.Values.SelectMany(files => files)
            .Select(file => ResolveOwningFolder(file.FilePath!, allFolders)?.Id).Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
        if (sourceFolders.Count == 0)
            sourceFolders = source.OtherChannelFiles.Values.SelectMany(files => files)
                .Select(file => ResolveOwningFolder(file.FilePath!, allFolders)?.Id).Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
        var winnerFolders = winner.EligibleFiles.Values.Concat(winner.OtherChannelFiles.Values).SelectMany(files => files)
            .Select(file => ResolveOwningFolder(file.FilePath!, allFolders)?.Id).Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
        var commonFolders = sourceFolders.Intersect(winnerFolders).ToList();
        long? scopeFolder = request.FolderId.HasValue
            ? (commonFolders.Contains(request.FolderId.Value) ? request.FolderId : null)
            : (commonFolders.Count == 1 ? commonFolders[0] : null);
        var scopeBlockers = new List<string>();
        if (!scopeFolder.HasValue)
            scopeBlockers.Add(commonFolders.Count > 1 && !request.FolderId.HasValue
                ? "Select one library folder before merging; both editions exist in more than one folder."
                : "Both editions must be in the same library folder for this audio channel; cross-library merges are not allowed.");
        winner = ScopeAlbumFiles(winner, scopeFolder, allFolders);
        source = ScopeAlbumFiles(source, scopeFolder, allFolders);
        enabledFolders = allFolders.Where(folder => folder.Id == scopeFolder).ToList();

        var exclusions = allFiles.Where(file => ResolveOwningFolder(file.FilePath!, allFolders)?.Id != scopeFolder)
            .Select(file => new AlbumMergeExclusion(file.FilePath!, "File in another library folder is untouched by this merge.")).ToList();
        exclusions.AddRange(source.OtherChannelFiles.Values
            .SelectMany(files => files)
            .Where(file => !string.IsNullOrWhiteSpace(file.FilePath))
            .Select(file => new AlbumMergeExclusion(
                file.FilePath!,
                channel == AtmosChannel
                    ? "Stereo file excluded: a stereo edition cannot be merged into an Atmos edition."
                    : "Atmos file excluded: an Atmos edition cannot be merged into a stereo edition.")));
        exclusions.AddRange(winner.OtherChannelFiles.Values
            .SelectMany(files => files)
            .Where(file => !string.IsNullOrWhiteSpace(file.FilePath))
            .Select(file => new AlbumMergeExclusion(
                file.FilePath!,
                "File in the other audio channel is untouched by this merge.")));

        var blockers = scopeBlockers;
        var destinationDirectory = ResolveWinnerDirectory(winner, source, enabledFolders);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            blockers.Add("Could not resolve a destination folder inside an enabled music library folder.");
        }
        else if (!IsInsideEnabledFolder(destinationDirectory, enabledFolders))
        {
            blockers.Add("The destination folder is outside an enabled music library folder.");
            destinationDirectory = null;
        }

        var winnerByIdentity = new Dictionary<string, (long TrackId, string Path)>(StringComparer.Ordinal);
        var usedSlots = new HashSet<(int Disc, int Track)>();
        foreach (var pair in winner.EligibleFiles)
        {
            if (!pair.Value.Any(file => IOFile.Exists(file.FilePath ?? string.Empty)))
            {
                continue;
            }

            var winnerTrack = winner.Tracks[pair.Key];
            var identity = BuildIdentityKey(
                winnerTrack,
                winner.Links.GetValueOrDefault(pair.Key),
                winner.IsrcByTrack.GetValueOrDefault(pair.Key));
            if (identity != null)
            {
                winnerByIdentity.TryAdd(identity, (pair.Key, pair.Value[0].FilePath!));
            }

            if (winnerTrack.TrackNo is > 0)
            {
                usedSlots.Add((NormalizeDisc(winnerTrack.Disc), winnerTrack.TrackNo.Value));
            }
        }

        // Reserve valid incoming slots first, then allocate replacements after the occupied
        // range of each disc. Slots are (disc, track), and every assignment is added before
        // the next one so two incoming recordings can never share a final position.
        var numberingCandidates = new List<(long TrackId, int Disc, int? Desired)>();
        foreach (var pair in source.EligibleFiles)
        {
            var candidate = source.Tracks[pair.Key];
            var candidateIdentity = BuildIdentityKey(
                candidate,
                source.Links.GetValueOrDefault(candidate.Id),
                source.IsrcByTrack.GetValueOrDefault(candidate.Id));
            if (candidateIdentity != null && winnerByIdentity.ContainsKey(candidateIdentity))
            {
                continue;
            }

            var hasFile = pair.Value.Any(file => IOFile.Exists(file.FilePath ?? string.Empty));
            if (!hasFile && destinationDirectory != null && pair.Value.Count > 0
                && !string.IsNullOrWhiteSpace(pair.Value[0].FilePath)
                && IOFile.Exists(Path.Combine(
                    destinationDirectory, Path.GetFileName(pair.Value[0].FilePath))))
            {
                hasFile = true;
            }

            if (!hasFile)
            {
                continue;
            }

            numberingCandidates.Add((
                candidate.Id,
                NormalizeDisc(candidate.Disc),
                candidate.TrackNo is > 0 ? candidate.TrackNo.Value : null));
        }

        var assignedSlots = new Dictionary<long, int>();
        foreach (var candidate in numberingCandidates
            .Where(candidate => candidate.Desired.HasValue)
            .OrderBy(candidate => candidate.Disc)
            .ThenBy(candidate => candidate.Desired!.Value)
            .ThenBy(candidate => candidate.TrackId))
        {
            if (usedSlots.Add((candidate.Disc, candidate.Desired!.Value)))
            {
                assignedSlots[candidate.TrackId] = candidate.Desired.Value;
            }
        }

        foreach (var candidate in numberingCandidates
            .Where(candidate => !assignedSlots.ContainsKey(candidate.TrackId))
            .OrderBy(candidate => candidate.Disc)
            .ThenBy(candidate => candidate.Desired ?? int.MaxValue)
            .ThenBy(candidate => candidate.TrackId))
        {
            var slot = usedSlots
                .Where(used => used.Disc == candidate.Disc)
                .Select(used => used.Track)
                .DefaultIfEmpty(0).Max() + 1;
            while (!usedSlots.Add((candidate.Disc, slot)))
            {
                slot++;
            }

            assignedSlots[candidate.TrackId] = slot;
        }

        var winnerAlbumIds = await LoadAlbumIdentityValuesAsync(winnerAlbum.Id, cancellationToken);
        var sourceAlbumIds = await LoadAlbumIdentityValuesAsync(sourceAlbum.Id, cancellationToken);
        var validatedTarget = await LoadValidatedTracklistAsync(winnerAlbumIds, cancellationToken);
        if (validatedTarget.ProviderEvidenceExpected && !validatedTarget.HasProviderEvidence)
        {
            blockers.Add(
                $"The kept edition has a confirmed provider album ID but its validated tracklist is unavailable ({validatedTarget.FailureReason}); "
                + "no target position may be inferred from local files.");
        }

        // When the kept edition's validated tracklist is available it is the sole authority
        // for target (disc, track) positions. A source position is never evidence of a target
        // position; unmatched or ambiguous recordings block instead of being allocated a slot.
        var validatedDiscs = new Dictionary<long, int>();
        if (validatedTarget.HasProviderEvidence)
        {
            var validatedTargetByKey = BuildTargetKeyIndex(validatedTarget.Tracks);
            foreach (var candidate in numberingCandidates)
            {
                var links = source.Links.GetValueOrDefault(candidate.TrackId);
                var target = ResolveUniqueTarget(
                    links?.Isrc ?? source.IsrcByTrack.GetValueOrDefault(candidate.TrackId),
                    links?.SpotifyTrackId,
                    validatedTargetByKey,
                    source.Tracks[candidate.TrackId].Title,
                    blockers);
                if (target?.TrackNumber is not > 0)
                {
                    continue;
                }

                assignedSlots[candidate.TrackId] = target.TrackNumber.Value;
                validatedDiscs[candidate.TrackId] = target.DiscNumber is > 0 ? target.DiscNumber.Value : 1;
            }
        }

        var participatingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in numberingCandidates)
        {
            foreach (var file in source.EligibleFiles[candidate.TrackId])
            {
                if (!string.IsNullOrWhiteSpace(file.FilePath) && IOFile.Exists(file.FilePath))
                {
                    participatingPaths.Add(Path.GetFullPath(file.FilePath));
                }
            }
        }

        foreach (var pair in winner.EligibleFiles)
        {
            foreach (var file in pair.Value)
            {
                if (!string.IsNullOrWhiteSpace(file.FilePath) && IOFile.Exists(file.FilePath))
                {
                    participatingPaths.Add(Path.GetFullPath(file.FilePath));
                }
            }
        }

        // Different standard/deluxe album IDs are expected inputs: the winner's established
        // identity replaces them. A file-level ID with no confirmed winner value cannot be
        // replaced safely, so it is an explicit blocker rather than a silent successful merge.
        foreach (var path in participatingPaths)
        {
            foreach (var provider in AutoTagIdentityTags.KnownProviders)
            {
                foreach (var name in LocalAutoTagRunner.IdentityRawNames(provider, ProviderIdentityField.AlbumId))
                {
                    var embedded = LocalAutoTagRunner.ReadRawIdentityValue(path, name);
                    if (string.IsNullOrWhiteSpace(embedded))
                    {
                        continue;
                    }

                    if (!winnerAlbumIds.TryGetValue(provider, out var winnerValue))
                    {
                        blockers.Add(
                            $"{path}: {name}='{embedded.Trim()}' has no confirmed winner {provider} album identity; "
                            + "the merge cannot establish a consistent album identity.");
                        continue;
                    }

                    if (!AlbumIdentityValueEquals(provider, embedded, winnerValue))
                    {
                        // Reviewed replacement; the exact before-image is journaled with the action.
                    }
                }
            }
        }

        var finalDiscs = new HashSet<int>();
        foreach (var pair in winner.EligibleFiles)
        {
            finalDiscs.Add(NormalizeDisc(winner.Tracks[pair.Key].Disc));
        }

        foreach (var candidate in numberingCandidates)
        {
            finalDiscs.Add(validatedDiscs.GetValueOrDefault(candidate.TrackId, candidate.Disc));
        }

        var finalDiscTracks = new Dictionary<int, int>();
        foreach (var pair in winner.EligibleFiles)
        {
            var disc = NormalizeDisc(winner.Tracks[pair.Key].Disc);
            finalDiscTracks[disc] = finalDiscTracks.GetValueOrDefault(disc) + 1;
        }

        foreach (var candidate in numberingCandidates)
        {
            var disc = validatedDiscs.GetValueOrDefault(candidate.TrackId, candidate.Disc);
            finalDiscTracks[disc] = finalDiscTracks.GetValueOrDefault(disc) + 1;
        }

        var reviewedDiscTotal = validatedTarget.DiscTotal ?? (finalDiscs.Count == 0 ? 1 : finalDiscs.Max());
        var reviewedTrackTotal = validatedTarget.TrackTotal;

        var originalState = await LoadOriginalTrackStateAsync(
            winner.EligibleFiles.Keys.Concat(source.EligibleFiles.Keys).Distinct().ToList(),
            cancellationToken);
        var expectedAudioRows = await LoadExpectedAudioRowsAsync(
            source.EligibleFiles.Values.SelectMany(files => files)
                .Where(file => file.AudioFileId.HasValue)
                .Select(file => file.AudioFileId!.Value).Distinct().ToList(),
            cancellationToken);
        var expectedLinks = await LoadTrackLinksAsync(
            source.EligibleFiles.Keys.Concat(winner.EligibleFiles.Keys).Distinct().ToList(),
            cancellationToken);

        var ownershipFiles = source.EligibleFiles.Values.Concat(winner.EligibleFiles.Values)
            .SelectMany(files => files)
            .Where(file => file.AudioFileId.HasValue && file.AudioFileId.Value > 0
                && !string.IsNullOrWhiteSpace(file.FilePath))
            .GroupBy(file => file.AudioFileId!.Value)
            .ToDictionary(group => group.Key, group => group.First().FilePath!);
        await using (var ownershipConnection = new SqliteConnection(_connectionString))
        {
            await ownershipConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (audioId, path) in ownershipFiles)
            {
                var check = await CheckAudioFileOwnershipAsync(
                    ownershipConnection, null, audioId, cancellationToken).ConfigureAwait(false);
                if (!check.Valid)
                {
                    blockers.Add($"{path}: {check.Reason}.");
                }
            }
        }

        var moves = new List<PlannedMove>();
        var overlaps = new List<AlbumMergeOverlap>();
        foreach (var pair in source.EligibleFiles)
        {
            var track = source.Tracks[pair.Key];
            var file = pair.Value.FirstOrDefault(candidate => IOFile.Exists(candidate.FilePath ?? string.Empty));
            var recoveredFile = false;
            if (file == null && destinationDirectory != null && pair.Value.Count > 0
                && !string.IsNullOrWhiteSpace(pair.Value[0].FilePath))
            {
                // An interrupted run can leave the audio at the destination while the DB
                // still points at the source. Keep that file in the preview so re-applying
                // repairs the index instead of reporting the source as missing.
                var candidateDestination = Path.Combine(
                    destinationDirectory, Path.GetFileName(pair.Value[0].FilePath));
                if (IOFile.Exists(candidateDestination))
                {
                    file = pair.Value[0];
                    recoveredFile = true;
                }
            }

            if (file == null || string.IsNullOrWhiteSpace(file.FilePath))
            {
                exclusions.Add(new AlbumMergeExclusion(
                    pair.Value.FirstOrDefault()?.FilePath ?? track.Title,
                    "No readable file was found for this track in the selected audio channel."));
                continue;
            }

            var identity = BuildIdentityKey(
                track,
                source.Links.GetValueOrDefault(track.Id),
                source.IsrcByTrack.GetValueOrDefault(track.Id));
            if (identity != null && winnerByIdentity.TryGetValue(identity, out var winnerTrack))
            {
                overlaps.Add(new AlbumMergeOverlap(
                    track.Id,
                    track.Title,
                    winnerTrack.Path,
                    file.FilePath,
                    overlapPolicy == SkipLoserOverlaps
                        ? "Winner copy kept; source copy left in place (nothing deleted)."
                        : "Both copies kept; no file was moved."));
                continue;
            }

            var assignedTrackNo = assignedSlots.TryGetValue(track.Id, out var slot)
                ? slot : track.TrackNo;

            var destinationPath = destinationDirectory == null
                ? string.Empty
                : recoveredFile
                    ? Path.Combine(destinationDirectory, Path.GetFileName(file.FilePath))
                    : BuildAvailablePath(Path.Combine(destinationDirectory, Path.GetFileName(file.FilePath)));
            var sidecars = destinationDirectory == null
                ? Array.Empty<PlannedSidecar>()
                : BuildSidecarPairs(file.FilePath, destinationPath);
            var owningFolder = string.IsNullOrWhiteSpace(destinationPath)
                ? null
                : ResolveOwningFolder(destinationPath, enabledFolders);
            if (!string.IsNullOrWhiteSpace(destinationPath) && owningFolder == null)
            {
                blockers.Add($"The destination folder for '{track.Title}' cannot be resolved to exactly one enabled library folder.");
            }

            foreach (var sidecar in sidecars)
            {
                if (IOFile.Exists(sidecar.DestinationPath))
                {
                    blockers.Add($"Sidecar destination already exists: {sidecar.DestinationPath}");
                }
            }

            originalState.TryGetValue(track.Id, out var original);
            var audioFileId = file.AudioFileId ?? 0;
            expectedAudioRows.TryGetValue(audioFileId, out var audioRow);
            if (audioRow?.FolderId != scopeFolder || owningFolder?.Id != scopeFolder)
                blockers.Add($"The indexed source and destination for '{track.Title}' must belong to the same reviewed library folder.");
            foreach (var copy in pair.Value.Where(candidate => candidate.AudioFileId != file.AudioFileId))
                exclusions.Add(new AlbumMergeExclusion(copy.FilePath!, "Additional physical copy stays on the original edition."));
            var physicalPath = IOFile.Exists(file.FilePath) ? file.FilePath : destinationPath;
            var physical = string.IsNullOrWhiteSpace(physicalPath)
                ? new PhysicalTagSnapshot(
                    string.Empty, Array.Empty<string>(), 0, 0,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), 0, 0, false,
                    Array.Empty<PhysicalPictureBefore>(), "[]", string.Empty, string.Empty)
                : CapturePhysicalTags(physicalPath, winnerAlbumIds);
            moves.Add(new PlannedMove(
                track.Id,
                track.Title,
                file.AudioFileId,
                file.FilePath,
                destinationPath,
                owningFolder?.Id ?? 0,
                owningFolder == null || string.IsNullOrWhiteSpace(destinationPath)
                    ? Path.GetFileName(destinationPath)
                    : ComputeRelativePath(owningFolder.RootPath, destinationPath),
                assignedTrackNo,
                validatedDiscs.GetValueOrDefault(track.Id, NormalizeDisc(track.Disc)),
                winnerAlbum.Title,
                artistName,
                original?.Album ?? string.Empty,
                original?.AlbumArtist,
                original?.TrackNo,
                original?.Disc,
                DescribeSourceEvidence(
                    recoveredFile && !IOFile.Exists(file.FilePath) ? destinationPath : file.FilePath),
                sidecars,
                physical.Album,
                physical.AlbumArtists,
                physical.Track,
                physical.Disc,
                physical.Captured,
                file.FilePath,
                audioRow?.RelativePath ?? string.Empty,
                audioRow?.FolderId ?? 0,
                sourceAlbum.Id,
                original?.Album ?? string.Empty,
                original?.AlbumArtist,
                original?.TrackNo,
                original?.Disc,
                expectedLinks.GetValueOrDefault(track.Id) ?? Array.Empty<long>(),
                recoveredFile && !IOFile.Exists(file.FilePath)
                    ? ComputeFileHash(destinationPath) : string.Empty,
                reviewedTrackTotal ?? finalDiscTracks.GetValueOrDefault(NormalizeDisc(track.Disc)),
                reviewedDiscTotal,
                physical.Identity,
                physical.TrackTotal,
                physical.DiscTotal,
                physical.PhysicalPicturesBefore,
                physical.ReleaseDate,
                physical.Artists));
        }

        var targetByKey = validatedTarget.HasProviderEvidence
            ? BuildTargetKeyIndex(validatedTarget.Tracks)
            : new Dictionary<string, List<SpotifyTrackSummary>>(StringComparer.OrdinalIgnoreCase);
        var winnerMetadataMoves = new List<PlannedMove>();
        foreach (var pair in winner.EligibleFiles)
        {
            var winnerTrack = winner.Tracks[pair.Key];
            var winnerLinks = winner.Links.GetValueOrDefault(winnerTrack.Id);
            var winnerTarget = validatedTarget.HasProviderEvidence
                ? ResolveUniqueTarget(
                    winnerLinks?.Isrc ?? winner.IsrcByTrack.GetValueOrDefault(winnerTrack.Id),
                    winnerLinks?.SpotifyTrackId,
                    targetByKey,
                    winnerTrack.Title,
                    blockers)
                : null;
            var winnerAssignedTrack = winnerTarget?.TrackNumber ?? 0;
            foreach (var file in pair.Value)
            {
                if (string.IsNullOrWhiteSpace(file.FilePath) || !IOFile.Exists(file.FilePath))
                {
                    continue;
                }

                var path = Path.GetFullPath(file.FilePath);
                originalState.TryGetValue(winnerTrack.Id, out var original);
                var disc = winnerTarget?.DiscNumber ?? NormalizeDisc(winnerTrack.Disc);
                var physical = CapturePhysicalTags(path, winnerAlbumIds);
                winnerMetadataMoves.Add(new PlannedMove(
                    winnerTrack.Id,
                    winnerTrack.Title,
                    file.AudioFileId,
                    path,
                    path,
                    0,
                    string.Empty,
                    winnerAssignedTrack,
                    disc,
                    winnerAlbum.Title,
                    artistName,
                    original?.Album ?? string.Empty,
                    original?.AlbumArtist,
                    original?.TrackNo,
                    original?.Disc,
                    ComputeFileHash(path),
                    Array.Empty<PlannedSidecar>(),
                    physical.Album,
                    physical.AlbumArtists,
                    physical.Track,
                    physical.Disc,
                    physical.Captured,
                    path,
                    string.Empty,
                    0,
                    winnerAlbum.Id,
                    original?.Album ?? string.Empty,
                    original?.AlbumArtist,
                    original?.TrackNo,
                    original?.Disc,
                    Array.Empty<long>(),
                    string.Empty,
                    reviewedTrackTotal ?? finalDiscTracks.GetValueOrDefault(disc),
                    reviewedDiscTotal,
                    physical.Identity,
                    physical.TrackTotal,
                    physical.DiscTotal,
                    physical.PhysicalPicturesBefore,
                    physical.ReleaseDate,
                    physical.Artists,
                    MetadataOnly: true));
            }
        }

        if (moves.Count == 0 && overlaps.Count == 0)
        {
            blockers.Add("No tracks from these editions are available in the selected audio channel.");
        }

        // Preserve the original album row when another physical variant stays behind.
        // The selected file gets a reviewed album membership, not another recording ID.
        for (var index = 0; index < moves.Count; index++)
        {
            var move = moves[index];
            moves[index] = move with
            {
                SplitMembership = move.ExpectedAudioFileIds.Any(id => id != move.AudioFileId)
            };
        }

        var (comparisons, unverified) = BuildComparisons(
            moves, winner, source, winnerAlbumIds, sourceAlbumIds, winnerByIdentity,
            winnerOfficial, sourceOfficial);

        return new MergePlan(
            moves,
            overlaps,
            exclusions,
            blockers,
            channel,
            overlapPolicy,
            winnerAlbum.Title,
            sourceAlbum.Title,
            artistName,
            winnerOfficial,
            sourceOfficial,
            winnerOverridden,
            BuildRowStateEvidence(winner, source, originalState),
            winnerAlbumIds,
            winnerMetadataMoves,
            scopeFolder,
            comparisons,
            unverified);
    }

    // Serializes conflicting album operations in this process. A lock file in the manifest
    // directory extends the same guarantee to other processes sharing this library.
    private static readonly SemaphoreSlim MergeLock = new(1, 1);

    private async Task<T> WithMergeLockAsync<T>(
        Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await MergeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var processLock = await AcquireProcessLockAsync(cancellationToken)
                .ConfigureAwait(false);
            return await action().ConfigureAwait(false);
        }
        finally
        {
            MergeLock.Release();
        }
    }

    private async Task<FileStream> AcquireProcessLockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_manifestDirectory);
        var path = Path.Combine(_manifestDirectory, "merge.lock");
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 40)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<AlbumMergeApplyResult> ApplyAsync(
        AlbumMergeRequest request, string fingerprint, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        NormalizeRequest(request, out _, out _);
        return await WithMergeLockAsync(async () =>
        {
            // A completed operation is recognized before the reviewed plan is rebuilt: after
            // every source track moves, the source edition may no longer exist. The exact
            // fingerprint, folder, pair, channel and overlap policy still have to match the
            // reviewed operation, and all of its files must still be in that folder.
            var completedForRepeat = await FindCompletedForRepeatApplyAsync(
                request, fingerprint, cancellationToken).ConfigureAwait(false);
            if (completedForRepeat != null)
            {
                return ToResult(completedForRepeat);
            }

            // Rebuild and revalidate under the mutation lock: any changed path, sidecar,
            // number, tag or file evidence invalidates the previously reviewed plan.
            var plan = await BuildPlanAsync(request, cancellationToken);
            if (plan.Moves.Count == 0)
            {
                // After a successful merge there are no eligible source tracks left. A repeated
                // apply of the same selection reports the existing operation instead of
                // creating a second one or moving a suffixed copy. This check must precede the
                // fingerprint comparison: the source rows have legitimately changed by then.
                // The reviewed fingerprint identifies the original operation; the resolved
                // folder scopes it to the reviewed library root. Never return an unrelated
                // success from another folder or another reviewed pair.
                var completed = FindManifestByRequest(
                    request, completedOnly: true, plan.FolderId, fingerprint);
                if (completed != null)
                {
                    return ToResult(completed);
                }
            }

            var currentFingerprint = ComputeFingerprint(request, plan);
            if (!string.Equals(currentFingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The merge preview changed. Review it again before applying.");
            }

            if (plan.Blockers.Count > 0)
            {
                throw new InvalidOperationException(string.Join(" ", plan.Blockers));
            }

            // Resume only the exact reviewed operation in the resolved folder. There is no
            // request-shape fallback that could replay another folder's unfinished journal.
            var pending = FindPendingManifest(request, currentFingerprint, plan.FolderId);
            if (pending != null && pending.Recoverable)
            {
                // A repeated or conflicting apply resumes the in-flight reviewed journal
                // instead of moving the same files a second time or choosing new names.
                return await RecoverCoreAsync(pending, cancellationToken).ConfigureAwait(false);
            }

            var operationId = Guid.NewGuid().ToString("N");
            var manifest = ToJournal(operationId, request, plan, currentFingerprint);
            WriteManifest(manifest); // journal is durable before the first file/tag mutation
            return await ExecuteManifestAsync(manifest, plan, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AlbumMergeApplyResult> RecoverAsync(
        string operationId, CancellationToken cancellationToken)
    {
        return await WithMergeLockAsync(async () =>
        {
            // Read after acquiring the lock so a second caller cannot replay a stale snapshot.
            var manifest = ReadManifest(operationId)
                ?? throw new InvalidOperationException("Merge operation not found.");
            if (!manifest.Recoverable)
            {
                throw new InvalidOperationException("This operation predates the durable recovery journal and cannot be resumed automatically.");
            }

            return await RecoverCoreAsync(manifest, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AlbumMergeApplyResult> RetryEnhancementAsync(
        string operationId, CancellationToken cancellationToken)
    {
        return await WithMergeLockAsync(async () =>
        {
            var manifest = ReadManifest(operationId)
                ?? throw new InvalidOperationException("Merge operation not found.");
            if (!manifest.MigrationCompleted)
            {
                throw new InvalidOperationException("This merge has not completed its migration phase.");
            }

            var errors = manifest.Errors.ToList();
            var jobIds = await SubmitEnhancementAsync(manifest, cancellationToken, errors);
            manifest = manifest with
            {
                EnhancementJobIds = jobIds,
                Errors = errors,
                Phase = jobIds.Count > 0 ? PhaseEnhancementPending : PhaseCompleted
            };
            WriteManifest(manifest);
            return ToResult(manifest);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AlbumMergeApplyResult?> GetOperationAsync(
        string operationId, CancellationToken cancellationToken)
    {
        var manifest = ReadManifest(operationId);
        if (manifest is null)
        {
            return null;
        }

        if (string.Equals(manifest.Phase, PhaseEnhancementPending, StringComparison.Ordinal)
            && AllEnhancementJobsCompleted(manifest))
        {
            return await CompleteEnhancementAsync(operationId, cancellationToken).ConfigureAwait(false);
        }

        return ToResult(manifest);
    }

    private void OnEnhancementJobCompleted(AutoTagJob job)
    {
        if (job is null || !string.Equals(job.Status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = ReconcileEnhancementCompletionAsync(job);
    }

    private async Task ReconcileEnhancementCompletionAsync(AutoTagJob job)
    {
        try
        {
            foreach (var manifest in EnumeratePendingEnhancementManifests())
            {
                if (!manifest.EnhancementJobIds.Contains(job.Id, StringComparer.OrdinalIgnoreCase)
                    || !AllEnhancementJobsCompleted(manifest))
                {
                    continue;
                }

                await CompleteEnhancementAsync(manifest.OperationId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Album merge completion could not be reconciled after job {JobId}.", job.Id);
        }
    }

    private IReadOnlyList<MergeManifest> EnumeratePendingEnhancementManifests()
    {
        if (!Directory.Exists(_manifestDirectory))
        {
            return Array.Empty<MergeManifest>();
        }

        var result = new List<MergeManifest>();
        foreach (var path in Directory.EnumerateFiles(_manifestDirectory, "*.json"))
        {
            try
            {
                var manifest = ReadManifest(Path.GetFileNameWithoutExtension(path));
                if (manifest is not null
                    && string.Equals(manifest.Phase, PhaseEnhancementPending, StringComparison.Ordinal))
                {
                    result.Add(manifest);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogDebug(ex, "Skipping unreadable album merge journal {Path}.", path);
            }
        }

        return result;
    }

    private bool AllEnhancementJobsCompleted(MergeManifest manifest)
    {
        if (_autoTagService is null || manifest.EnhancementJobIds.Count == 0)
        {
            return false;
        }

        foreach (var jobId in manifest.EnhancementJobIds)
        {
            var job = _autoTagService.GetJob(jobId);
            if (job is null
                || !string.Equals(job.Status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<AlbumMergeApplyResult> RecoverCoreAsync(
        MergeManifest manifest,
        CancellationToken cancellationToken)
    {
        if (string.Equals(manifest.Phase, PhaseCompleted, StringComparison.Ordinal))
        {
            return ToResult(manifest);
        }

        var plan = PlanFromJournal(manifest);
        return await ExecuteManifestAsync(manifest, plan, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AlbumMergeApplyResult> ExecuteManifestAsync(
        MergeManifest manifest,
        MergePlan plan,
        CancellationToken cancellationToken)
    {
        var errors = manifest.Errors.ToList();

        if (!manifest.IndexCommitted)
        {
            var committed = await ProbeCommittedIndexAsync(manifest, cancellationToken);
            if (committed.All)
            {
                manifest = manifest with { IndexCommitted = true, Moves = committed.Moves, Phase = PhaseCommitted };
                WriteManifest(manifest);
            }
            else if (committed.Any)
            {
                errors.Add("The committed destination already exists but its content or membership cannot be verified; files were left untouched for recovery.");
                manifest = manifest with { Phase = PhaseRecoveryRequired, Errors = errors };
                WriteManifest(manifest);
                return ToResult(manifest);
            }
        }

        if (manifest.IndexCommitted)
        {
            // Native DB commit evidence does not prove sidecar completion. Reuse the same
            // hash/sidecar rules as ordinary file recovery, outside the SQLite transaction.
            var recoveredMoves = new List<ManifestMove>();
            foreach (var action in manifest.Moves)
            {
                if (string.IsNullOrWhiteSpace(action.EvidenceAfterTag)
                    || !string.Equals(ComputeFileHash(action.NewPath), action.EvidenceAfterTag, StringComparison.Ordinal))
                {
                    errors.Add($"The committed destination already exists but is not the reviewed recording: {action.NewPath}");
                    recoveredMoves.Add(action with { State = "conflict", Completed = false });
                    continue;
                }
                var sidecars = ProcessSidecars(action.SidecarPairs, errors);
                var complete = sidecars.All(sidecar => sidecar.Completed);
                recoveredMoves.Add(action with { SidecarPairs = sidecars, State = complete ? "indexed" : "sidecar_pending", Completed = complete });
            }
            var metadata = new List<ManifestMove>();
            foreach (var action in manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>())
            {
                var valid = !string.IsNullOrWhiteSpace(action.EvidenceAfterTag)
                    && string.Equals(ComputeFileHash(action.OldPath), action.EvidenceAfterTag, StringComparison.Ordinal);
                if (!valid) errors.Add($"Winner metadata no longer matches the committed file: {action.OldPath}");
                metadata.Add(action with { State = valid ? "moved" : "conflict", Completed = valid });
            }
            manifest = manifest with { Moves = recoveredMoves, WinnerMetadataMoves = metadata, Errors = errors };
            if (recoveredMoves.Any(IsUnresolvedAction) || metadata.Any(IsUnresolvedAction))
            {
                manifest = manifest with { Phase = PhaseRecoveryRequired, CompletedUtc = null };
                WriteManifest(manifest);
                return ToResult(manifest);
            }
            WriteManifest(manifest);
        }

        if (!manifest.IndexCommitted)
        {
            manifest = manifest with { Phase = PhaseFilesInProgress, Errors = errors };
            WriteManifest(manifest);
            _beforeFileWork?.Invoke();

            var moves = manifest.Moves.ToList();
            for (var index = 0; index < moves.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = moves[index];
                if (string.Equals(action.State, "indexed", StringComparison.Ordinal))
                {
                    continue;
                }

                var planned = plan.Moves.FirstOrDefault(candidate =>
                    candidate.TrackId == action.TrackId
                    && string.Equals(candidate.SourcePath, action.OldPath, StringComparison.OrdinalIgnoreCase));
                if (planned == null)
                {
                    errors.Add($"Track {action.TrackId}: the reviewed move is unavailable; recovery is required.");
                    moves[index] = action with { State = "failed" };
                    manifest = manifest with { Moves = moves, Errors = errors };
                    WriteManifest(manifest);
                    continue;
                }

                var outcome = await MoveFilePhase(planned, action, errors, candidate =>
                {
                    moves[index] = candidate;
                    manifest = manifest with
                    {
                        Moves = moves,
                        Errors = errors,
                        AffectedFilePaths = moves
                            .Where(move => string.Equals(move.State, "moved", StringComparison.Ordinal)
                                || string.Equals(move.State, "indexed", StringComparison.Ordinal))
                            .Select(move => move.NewPath)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList()
                    };
                    WriteManifest(manifest); // durable pre-move checkpoint
                    return Task.CompletedTask;
                },
                manifest.AlbumIds ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
                .ConfigureAwait(false);
                moves[index] = action with
                {
                    State = outcome.State,
                    Completed = string.Equals(outcome.State, "moved", StringComparison.Ordinal),
                    SidecarPairs = outcome.Sidecars,
                    EvidenceAfterTag = string.IsNullOrWhiteSpace(outcome.EvidenceAfterTag)
                        ? action.EvidenceAfterTag : outcome.EvidenceAfterTag
                };
                manifest = manifest with
                {
                    Moves = moves,
                    Errors = errors,
                    AffectedFilePaths = moves
                        .Where(move => string.Equals(move.State, "moved", StringComparison.Ordinal)
                            || string.Equals(move.State, "indexed", StringComparison.Ordinal))
                        .Select(move => move.NewPath)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList()
                };
                WriteManifest(manifest); // per-action progress is durable
            }

            var metadataMoves = (manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>()).ToList();
            for (var index = 0; index < metadataMoves.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var action = metadataMoves[index];
                var planned = plan.WinnerMetadataMoves?.FirstOrDefault(candidate =>
                    candidate.TrackId == action.TrackId
                    && string.Equals(candidate.SourcePath, action.OldPath, StringComparison.OrdinalIgnoreCase));
                if (planned == null)
                {
                    errors.Add($"Winner file {action.OldPath}: reviewed metadata action is unavailable.");
                    metadataMoves[index] = action with { State = "failed" };
                    manifest = manifest with { WinnerMetadataMoves = metadataMoves, Errors = errors };
                    WriteManifest(manifest);
                    continue;
                }

                var outcome = await MoveFilePhase(
                    planned,
                    action,
                    errors,
                    candidate =>
                    {
                        metadataMoves[index] = candidate;
                        manifest = manifest with { WinnerMetadataMoves = metadataMoves, Errors = errors };
                        WriteManifest(manifest);
                        return Task.CompletedTask;
                    },
                    manifest.AlbumIds ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
                    .ConfigureAwait(false);
                metadataMoves[index] = action with
                {
                    State = outcome.State,
                    Completed = string.Equals(outcome.State, "moved", StringComparison.Ordinal),
                    EvidenceAfterTag = string.IsNullOrWhiteSpace(outcome.EvidenceAfterTag)
                        ? action.EvidenceAfterTag : outcome.EvidenceAfterTag
                };
                manifest = manifest with { WinnerMetadataMoves = metadataMoves, Errors = errors };
                WriteManifest(manifest);
            }

            // A partial tag write must be compensated before any path changes commit.
            if (manifest.Moves.Any(IsUnresolvedAction)
                || (manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>()).Any(IsUnresolvedAction))
            {
                manifest = CompensateManifestFiles(manifest, errors) with
                {
                    Phase = PhaseRecoveryRequired,
                    IndexCommitted = false,
                    CompletedUtc = null
                };
                WriteManifest(manifest);
                return ToResult(manifest);
            }

            manifest = manifest with { Phase = PhaseIndexPending, Errors = errors };
            WriteManifest(manifest);

            var (indexCommitted, updatedMoves) = await CommitIndexAsync(
                manifest, errors, cancellationToken).ConfigureAwait(false);
            if (indexCommitted) _afterIndexCommit?.Invoke(); // DB may be committed before its journal checkpoint.
            manifest = manifest with { Moves = updatedMoves, Errors = errors };

            if (!indexCommitted)
            {
                manifest = CompensateManifestFiles(manifest, errors) with
                {
                    Phase = PhaseRecoveryRequired,
                    IndexCommitted = false,
                    CompletedUtc = null
                };
                WriteManifest(manifest);
                return ToResult(manifest);
            }

            var unresolvedAfterIndex = manifest.Moves.Any(IsUnresolvedAction)
                || (manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>()).Any(IsUnresolvedAction);
            if (unresolvedAfterIndex)
            {
                manifest = CompensateManifestFiles(manifest, errors);
            }

            manifest = manifest with
            {
                IndexCommitted = !unresolvedAfterIndex,
                CompletedUtc = unresolvedAfterIndex ? null : DateTimeOffset.UtcNow,
                Phase = unresolvedAfterIndex ? PhaseRecoveryRequired : PhaseCommitted,
                Errors = errors
            };
            WriteManifest(manifest);
            if (unresolvedAfterIndex)
            {
                return ToResult(manifest);
            }
        }

        if (manifest.EnhancementJobIds.Count == 0)
        {
            manifest = manifest with { Phase = PhaseEnhancementPending, Errors = errors };
            WriteManifest(manifest);
            var jobIds = await SubmitEnhancementAsync(manifest, cancellationToken, errors).ConfigureAwait(false);
            manifest = manifest with { EnhancementJobIds = jobIds, Errors = errors };
        }

        var unresolved = manifest.Moves.Any(IsUnresolvedAction)
            || (manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>()).Any(IsUnresolvedAction);
        // Job submission is not completion. When a real enhancement job was submitted, the
        // operation stays pending until its final paths are verified (see CompleteEnhancementAsync).
        var awaitingEnhancement = manifest.EnhancementJobIds.Count > 0;
        var finalPathsValid = VerifyFinalPaths(manifest, errors);
        manifest = manifest with
        {
            Phase = unresolved || !finalPathsValid
                ? PhaseRecoveryRequired
                : awaitingEnhancement ? PhaseEnhancementPending : PhaseCompleted,
            Errors = errors
        };
        WriteManifest(manifest);
        return ToResult(manifest);
    }

    /// <summary>
    /// Finalizes an operation whose enhancement jobs have completed. The reviewed final
    /// paths must all exist and match the journaled evidence before success can be reported.
    /// </summary>
    public Task<AlbumMergeApplyResult?> CompleteEnhancementAsync(
        string operationId, CancellationToken cancellationToken)
    {
        return WithMergeLockAsync(async () =>
        {
            var manifest = ReadManifest(operationId);
            if (manifest is null
                || !string.Equals(manifest.Phase, PhaseEnhancementPending, StringComparison.Ordinal))
            {
                return manifest is null ? null : ToResult(manifest);
            }

            var errors = manifest.Errors.ToList();
            if (!VerifyFinalPaths(manifest, errors))
            {
                var failed = manifest with { Phase = PhaseRecoveryRequired, Errors = errors };
                WriteManifest(failed);
                return ToResult(failed);
            }

            var completed = manifest with { Phase = PhaseCompleted, Errors = errors };
            WriteManifest(completed);
            return ToResult(completed);
        }, cancellationToken);
    }

    private static bool VerifyFinalPaths(MergeManifest manifest, ICollection<string> errors)
    {
        var valid = true;
        foreach (var path in manifest.FinalPaths ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(path) || !IOFile.Exists(path))
            {
                errors.Add($"The reviewed final path is missing: {path}");
                valid = false;
            }
        }

        foreach (var move in manifest.Moves.Concat(manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>()))
        {
            if (string.IsNullOrWhiteSpace(move.EvidenceAfterTag) || !IOFile.Exists(move.NewPath))
            {
                continue;
            }

            if (!string.Equals(ComputeFileHash(move.NewPath), move.EvidenceAfterTag, StringComparison.Ordinal))
            {
                errors.Add($"The file at the reviewed final path is not the reviewed recording: {move.NewPath}");
                valid = false;
            }
        }

        return valid;
    }

    private static bool IsUnresolvedAction(ManifestMove move)
        => string.Equals(move.State, "failed", StringComparison.Ordinal)
            || string.Equals(move.State, "conflict", StringComparison.Ordinal)
            || string.Equals(move.State, "tagged", StringComparison.Ordinal)
            || string.Equals(move.State, "tagging", StringComparison.Ordinal)
            || string.Equals(move.State, "sidecar_pending", StringComparison.Ordinal)
            || (move.SidecarPairs ?? Array.Empty<ManifestSidecar>())
                .Any(sidecar => !sidecar.Completed);

    private sealed record MoveOutcome(
        string State, IReadOnlyList<ManifestSidecar> Sidecars, string EvidenceAfterTag);

    private async Task<MoveOutcome> MoveFilePhase(
        PlannedMove planned,
        ManifestMove action,
        ICollection<string> errors,
        Func<ManifestMove, Task> checkpoint,
        IReadOnlyDictionary<string, string> albumIds)
    {
        var sourcePath = Path.GetFullPath(planned.SourcePath);
        var destinationPath = Path.GetFullPath(planned.DestinationPath);
        var currentSidecars = action.SidecarPairs ?? Array.Empty<ManifestSidecar>();
        if (action.MetadataOnly)
        {
            if (!IOFile.Exists(sourcePath))
            {
                errors.Add($"Winner file is no longer available: {sourcePath}");
                return new MoveOutcome("failed", currentSidecars, action.EvidenceAfterTag);
            }

            // The before-image is already in the manifest. Record that a write may have
            // started before touching any field, including a save that fails partway.
            await checkpoint(action with { State = "tagging", Completed = false }).ConfigureAwait(false);
            try
            {
                WriteAlbumIdentity(
                    sourcePath,
                    planned.AlbumTitle,
                    planned.AlbumArtist,
                    planned.AssignedTrackNo,
                    planned.Disc,
                    albumIds,
                    planned.TrackTotal,
                    planned.DiscTotal,
                    _afterMetadataTagFieldsSaved);
                var evidence = ComputeFileHash(sourcePath);
                if (string.IsNullOrWhiteSpace(evidence))
                {
                    throw new IOException($"Could not capture winner metadata evidence: {sourcePath}");
                }

                await checkpoint(action with { State = "tagged", EvidenceAfterTag = evidence }).ConfigureAwait(false);
                _afterTagSave?.Invoke();
                return new MoveOutcome("moved", currentSidecars, evidence);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{planned.Title}: {ex.Message}");
                return new MoveOutcome("tagging", currentSidecars, action.EvidenceAfterTag);
            }
        }

        var sourceExists = IOFile.Exists(sourcePath);
        var destinationExists = IOFile.Exists(destinationPath);

        if (!sourceExists && destinationExists)
        {
            // A path or a matching filename is not identity. Only the content hash captured
            // after tag save, before the move, can promote this destination to "moved".
            if (string.IsNullOrWhiteSpace(action.EvidenceAfterTag)
                || !string.Equals(
                    ComputeFileHash(destinationPath), action.EvidenceAfterTag, StringComparison.Ordinal))
            {
                errors.Add($"{planned.Title}: destination does not contain the reviewed recording: {destinationPath}");
                return new MoveOutcome("conflict", currentSidecars, action.EvidenceAfterTag);
            }

            var sidecars = ProcessSidecars(action.SidecarPairs, errors);
            return new MoveOutcome(
                sidecars.All(sidecar => sidecar.Completed) ? "moved" : "sidecar_pending",
                sidecars,
                action.EvidenceAfterTag);
        }

        if (!sourceExists)
        {
            errors.Add($"{planned.Title}: source file is no longer available: {sourcePath}");
            return new MoveOutcome("failed", currentSidecars, action.EvidenceAfterTag);
        }

        if (destinationExists)
        {
            errors.Add($"{planned.Title}: destination already exists before the move: {destinationPath}");
            return new MoveOutcome("conflict", currentSidecars, action.EvidenceAfterTag);
        }

        try
        {
            WriteAlbumIdentity(
                sourcePath,
                planned.AlbumTitle,
                planned.AlbumArtist,
                planned.AssignedTrackNo,
                planned.Disc,
                albumIds,
                planned.TrackTotal,
                planned.DiscTotal);
            var evidence = ComputeFileHash(sourcePath);
            if (string.IsNullOrWhiteSpace(evidence))
            {
                throw new IOException($"Could not capture reviewed content evidence: {sourcePath}");
            }

            // Persist the post-tag hash and explicit pre-move state BEFORE touching the file.
            // A stop after the move can then recover from the durable evidence.
            await checkpoint(action with { State = "tagged", EvidenceAfterTag = evidence })
                .ConfigureAwait(false);
            _afterTagSave?.Invoke();
            if (!string.Equals(ComputeFileHash(sourcePath), evidence, StringComparison.Ordinal))
            {
                errors.Add($"{planned.Title}: source audio changed after the reviewed tag save: {sourcePath}");
                return new MoveOutcome("conflict", currentSidecars, evidence);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            IOFile.Move(sourcePath, destinationPath);
            _afterAudioMove?.Invoke();
            var sidecars = ProcessSidecars(action.SidecarPairs, errors);
            return new MoveOutcome(
                sidecars.All(sidecar => sidecar.Completed) ? "moved" : "sidecar_pending",
                sidecars,
                evidence);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file may still be at the source with its tags already changed. The tagged
            // state and its hash were journaled above, so compensation can restore exactly.
            var evidence = string.IsNullOrWhiteSpace(action.EvidenceAfterTag)
                ? ComputeFileHash(sourcePath) : action.EvidenceAfterTag;
            errors.Add($"{planned.Title}: {ex.Message}");
            return new MoveOutcome("tagged", currentSidecars, evidence);
        }
    }

    private static IReadOnlyList<ManifestSidecar> ProcessSidecars(
        IReadOnlyList<ManifestSidecar>? pairs, ICollection<string> errors)
    {
        // Completion is derived from current evidence on every pass. An inherited
        // Completed=true flag never survives an unreadable, changed or duplicated pair.
        var result = (pairs ?? Array.Empty<ManifestSidecar>())
            .Select(sidecar => sidecar with { Completed = false }).ToList();
        for (var index = 0; index < result.Count; index++)
        {
            var sidecar = result[index];
            var sourceExists = IOFile.Exists(sidecar.SourcePath);
            var destinationExists = IOFile.Exists(sidecar.DestinationPath);
            var expected = sidecar.SourceHash;

            if (destinationExists)
            {
                if (string.IsNullOrWhiteSpace(expected)
                    || !string.Equals(ComputeFileHash(sidecar.DestinationPath), expected, StringComparison.Ordinal))
                {
                    errors.Add($"Sidecar destination does not contain the reviewed lyrics: {sidecar.DestinationPath}");
                    continue;
                }

                if (sourceExists)
                {
                    errors.Add($"Reviewed sidecar is still present at source: {sidecar.SourcePath}");
                    continue;
                }

                result[index] = sidecar with { Completed = true };
                continue;
            }

            if (!sourceExists)
            {
                errors.Add($"Required sidecar is missing: {sidecar.SourcePath}");
                continue;
            }

            if (string.IsNullOrWhiteSpace(expected)
                || !string.Equals(ComputeFileHash(sidecar.SourcePath), expected, StringComparison.Ordinal))
            {
                errors.Add($"Sidecar source changed after review: {sidecar.SourcePath}");
                continue;
            }

            try
            {
                IOFile.Move(sidecar.SourcePath, sidecar.DestinationPath);
                result[index] = sidecar with { Completed = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{sidecar.SourcePath}: {ex.Message}");
            }
        }

        return result;
    }

    private sealed record IndexStateCheck(bool Valid, string Reason);

    /// <summary>
    /// The single ownership check used by preview and by the short index transaction.
    /// A physical file must belong to exactly one track row; shared track rows with several
    /// physical files are handled separately by the reviewed split plan.
    /// </summary>
    private static async Task<IndexStateCheck> CheckAudioFileOwnershipAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long audioFileId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(DISTINCT track_id) FROM track_local WHERE audio_file_id = $id;";
        command.Parameters.AddWithValue("$id", audioFileId);
        var owners = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        return owners switch
        {
            1 => new IndexStateCheck(true, string.Empty),
            0 => new IndexStateCheck(false, "audio file has no track owner"),
            _ => new IndexStateCheck(false, "ambiguous physical file ownership: linked to multiple track rows")
        };
    }

    /// <summary>
    /// Revalidates the reviewed state inside the short write transaction. A scanner or user
    /// action that changed links, ownership, album/numbering or the destination after preview
    /// invalidates the plan instead of being overwritten.
    /// </summary>
    private async Task<IndexStateCheck> ValidateIndexedStateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ManifestMove action,
        long winnerAlbumId,
        CancellationToken cancellationToken,
        IReadOnlySet<long>? selectedGroup = null)
    {
        await using var links = connection.CreateCommand();
        links.Transaction = transaction;
        links.CommandText = "SELECT audio_file_id FROM track_local WHERE track_id = $id;";
        links.Parameters.AddWithValue("$id", action.TrackId);
        var currentLinks = new HashSet<long>();
        await using (var reader = await links.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                currentLinks.Add(reader.GetInt64(0));
            }
        }

        if (action.ExpectedFolderId != action.OwningFolderId)
            return new IndexStateCheck(false, "cross-library folder relocation is not allowed");
        var expectedLinks = new HashSet<long>(action.ExpectedAudioFileIds ?? Array.Empty<long>());
        if (action.SplitMembership && action.EffectiveTrackId.HasValue)
            expectedLinks.ExceptWith(selectedGroup ?? new HashSet<long> { action.AudioFileId!.Value });
        if (!currentLinks.SetEquals(expectedLinks))
        {
            return new IndexStateCheck(false, "track_local membership changed after review");
        }

        await using var row = connection.CreateCommand();
        row.Transaction = transaction;
        row.CommandText = @"
SELECT af.path, af.relative_path, af.folder_id, f.enabled,
       t.album_id, t.tag_album, t.tag_album_artist, t.track_no, t.tag_track_no, t.disc, t.tag_disc, f.root_path
FROM audio_file af
JOIN folder f ON f.id = af.folder_id
JOIN track t ON t.id = $track
WHERE af.id = $audio;";
        row.Parameters.AddWithValue("$track", action.TrackId);
        row.Parameters.AddWithValue("$audio", action.AudioFileId!.Value);
        await using var audioReader = await row.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await audioReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new IndexStateCheck(false, "audio_file row is missing");
        }

        var path = audioReader.GetString(0);
        var relative = audioReader.IsDBNull(1) ? string.Empty : audioReader.GetString(1);
        var folderId = audioReader.GetInt64(2);
        if (audioReader.GetInt64(3) == 0)
        {
            return new IndexStateCheck(false, "audio_file folder is disabled");
        }

        var albumId = audioReader.GetInt64(4);
        var tagAlbum = audioReader.IsDBNull(5) ? string.Empty : audioReader.GetString(5);
        var tagAlbumArtist = audioReader.IsDBNull(6) ? null : audioReader.GetString(6);
        var trackNo = audioReader.IsDBNull(7) ? (int?)null : audioReader.GetInt32(7);
        var tagTrackNo = audioReader.IsDBNull(8) ? (int?)null : audioReader.GetInt32(8);
        var disc = audioReader.IsDBNull(9) ? (int?)null : audioReader.GetInt32(9);
        var tagDisc = audioReader.IsDBNull(10) ? (int?)null : audioReader.GetInt32(10);
        var folderRoot = audioReader.GetString(11);
        await audioReader.DisposeAsync();
        if (!LibraryFolderPathSafety.IsSameOrDescendantPath(action.OldPath, folderRoot)
            || !LibraryFolderPathSafety.IsSameOrDescendantPath(action.NewPath, folderRoot))
            return new IndexStateCheck(false, "the reviewed library folder root changed");
        await using (var roots = new SqliteCommand("SELECT id,root_path FROM folder WHERE enabled=1;", connection, transaction))
        await using (var reader = await roots.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var root = reader.GetString(1);
                if (reader.GetInt64(0) != action.OwningFolderId && root.Length >= folderRoot.Length
                    && (LibraryFolderPathSafety.IsSameOrDescendantPath(action.OldPath, root)
                        || LibraryFolderPathSafety.IsSameOrDescendantPath(action.NewPath, root)))
                    return new IndexStateCheck(false, "a different configured folder now owns the reviewed path");
            }
        }

        var alreadyIndexed = string.Equals(path, action.NewPath, StringComparison.OrdinalIgnoreCase)
            && (albumId == winnerAlbumId || (action.SplitMembership && action.EffectiveTrackId.HasValue));
        if (!alreadyIndexed)
        {
            if (!string.Equals(path, action.OldPath, StringComparison.OrdinalIgnoreCase)
                || folderId != action.ExpectedFolderId
                || !string.Equals(relative, action.ExpectedRelativePath, StringComparison.Ordinal))
            {
                return new IndexStateCheck(false, "audio_file path, folder or relative path changed after review");
            }

            if (albumId != action.ExpectedSourceAlbumId
                || !string.Equals(tagAlbum, action.ExpectedTagAlbum, StringComparison.Ordinal)
                || !string.Equals(tagAlbumArtist, action.ExpectedTagAlbumArtist, StringComparison.Ordinal)
                || trackNo != action.ExpectedTrackNo
                || tagTrackNo != action.ExpectedTrackNo
                || disc != action.ExpectedDisc
                || tagDisc != action.ExpectedDisc)
            {
                return new IndexStateCheck(false, "track album or numbering changed after review");
            }
        }

        if (action.SplitMembership && action.EffectiveTrackId.HasValue
            && (albumId != action.ExpectedSourceAlbumId
                || !string.Equals(tagAlbum, action.ExpectedTagAlbum, StringComparison.Ordinal)
                || !string.Equals(tagAlbumArtist, action.ExpectedTagAlbumArtist, StringComparison.Ordinal)
                || trackNo != action.ExpectedTrackNo || tagTrackNo != action.ExpectedTrackNo
                || disc != action.ExpectedDisc || tagDisc != action.ExpectedDisc))
            return new IndexStateCheck(false, "retained track metadata changed after review");

        await using var destination = connection.CreateCommand();
        destination.Transaction = transaction;
        destination.CommandText =
            "SELECT COUNT(*) FROM audio_file WHERE path = $path AND id <> $id;";
        destination.Parameters.AddWithValue("$path", action.NewPath);
        destination.Parameters.AddWithValue("$id", action.AudioFileId!.Value);
        var conflictingRows = Convert.ToInt64(
            await destination.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        return conflictingRows == 0
            ? new IndexStateCheck(true, string.Empty)
            : new IndexStateCheck(false, "destination path is owned by another audio file");
    }

    private async Task<(bool Committed, IReadOnlyList<ManifestMove> Moves)> CommitIndexAsync(
        MergeManifest manifest, ICollection<string> errors, CancellationToken cancellationToken)
    {
        var moves = manifest.Moves.ToList();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // Validate the complete reviewed snapshot before the first mutation. Otherwise a
            // later conflict could commit only the first half of a membership split.
            foreach (var action in moves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (action.State != "moved" || !action.AudioFileId.HasValue)
                    throw new InvalidOperationException("A reviewed audio action is not ready for the index transaction.");
                var check = await ValidateIndexedStateAsync(connection, transaction, action,
                    manifest.WinnerAlbumId, cancellationToken);
                if (!check.Valid) throw new InvalidOperationException($"Track {action.TrackId}: {check.Reason}");
                var ownership = await CheckAudioFileOwnershipAsync(
                    connection, transaction, action.AudioFileId.Value, cancellationToken).ConfigureAwait(false);
                if (!ownership.Valid)
                    throw new InvalidOperationException($"Track {action.TrackId}: {ownership.Reason}.");
            }

            var effectiveByOriginal = new Dictionary<long, long>();
            for (var index = 0; index < moves.Count; index++)
            {
                var action = moves[index];
                var effectiveTrackId = action.TrackId;
                if (action.SplitMembership)
                {
                    if (!effectiveByOriginal.TryGetValue(action.TrackId, out effectiveTrackId))
                    {
                        effectiveTrackId = await CloneRecordingMembershipAsync(
                            connection, transaction, action.TrackId, cancellationToken);
                        effectiveByOriginal.Add(action.TrackId, effectiveTrackId);
                    }
                    await using var relink = new SqliteCommand(@"
UPDATE track_local SET track_id=$target WHERE track_id=$original AND audio_file_id=$audio;", connection, transaction);
                    relink.Parameters.AddWithValue("$target", effectiveTrackId);
                    relink.Parameters.AddWithValue("$original", action.TrackId);
                    relink.Parameters.AddWithValue("$audio", action.AudioFileId!.Value);
                    if (await relink.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidOperationException("The selected file membership changed during the split.");
                }
                await PartitionFileMetadataAsync(connection, transaction, action, effectiveTrackId, manifest.Channel, cancellationToken);
                var affected = await RelocateAudioRowAsync(connection, transaction, action.AudioFileId!.Value,
                    effectiveTrackId, action.OldPath, action.NewPath, action.OwningFolderId, action.RelativePath,
                    manifest.WinnerAlbumId, manifest.WinnerTitle, manifest.WinnerArtist,
                    action.AssignedTrackNo, action.Disc, action.ExpectedFolderId, action.ExpectedRelativePath,
                    action.ExpectedSourceAlbumId, action.ExpectedTagAlbum, action.ExpectedTagAlbumArtist,
                    action.ExpectedTrackNo, action.ExpectedDisc, cancellationToken);
                if (affected != 1) throw new InvalidOperationException("The reviewed file or track row changed before commit.");
                await using (var total = new SqliteCommand("UPDATE track SET tag_track_total=$total WHERE id=$track;", connection, transaction))
                {
                    total.Parameters.AddWithValue("$total", action.TrackTotal);
                    total.Parameters.AddWithValue("$track", effectiveTrackId);
                    await total.ExecuteNonQueryAsync(cancellationToken);
                }
                await using var folder = new SqliteCommand(@"
INSERT INTO album_local(album_id,folder_id) VALUES($album,$folder) ON CONFLICT DO NOTHING;", connection, transaction);
                folder.Parameters.AddWithValue("$album", manifest.WinnerAlbumId);
                folder.Parameters.AddWithValue("$folder", action.OwningFolderId);
                await folder.ExecuteNonQueryAsync(cancellationToken);
                moves[index] = action with { State = "indexed", Completed = true, EffectiveTrackId = effectiveTrackId };
            }
            await using (var clean = new SqliteCommand(@"
DELETE FROM album_local WHERE album_id IN ($source,$winner) AND folder_id = $folder
AND NOT EXISTS (SELECT 1 FROM track t JOIN track_local tl ON tl.track_id=t.id
 JOIN audio_file af ON af.id=tl.audio_file_id WHERE t.album_id=album_local.album_id AND af.folder_id=album_local.folder_id);", connection, transaction))
            {
                clean.Parameters.AddWithValue("$source", manifest.SourceAlbumId);
                clean.Parameters.AddWithValue("$winner", manifest.WinnerAlbumId);
                clean.Parameters.AddWithValue("$folder",
                    manifest.FolderId ?? (moves.Count > 0 ? moves[0].OwningFolderId : 0));
                await clean.ExecuteNonQueryAsync(cancellationToken);
            }
            _beforeIndexCommit?.Invoke();
            await transaction.CommitAsync(cancellationToken);
            return (true, moves);
        }
        catch (OperationCanceledException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            errors.Add($"Library index update failed: {ex.Message}");
            _logger.LogWarning(ex, "Album merge index transaction failed for {OperationId}", manifest.OperationId);
            return (false, manifest.Moves);
        }
    }

    private static async Task<long> CloneRecordingMembershipAsync(
        SqliteConnection connection, SqliteTransaction transaction, long originalId, CancellationToken cancellationToken)
    {
        // Copy the existing row shape, including optional tag columns on upgraded DBs.
        // Table names below are fixed; PRAGMA identifiers are quoted, never user SQL.
        var columns = await RecordingColumnsAsync(connection, transaction, "track", cancellationToken);
        var fields = string.Join(',', columns.Where(column => column != "id").Select(QuoteColumn));
        await using var clone = new SqliteCommand($"INSERT INTO track({fields}) SELECT {fields} FROM track WHERE id=$old RETURNING id;", connection, transaction);
        clone.Parameters.AddWithValue("$old", originalId);
        var inserted = await clone.ExecuteScalarAsync(cancellationToken);
        if (inserted is null) throw new InvalidOperationException("Original recording row disappeared before split.");
        var targetId = Convert.ToInt64(inserted);
        foreach (var table in new[] { "track_source", "track_genre", "track_style", "track_mood", "track_remixer", "track_other_tag", "personal_genre_lock", "personal_genre_track" })
        {
            var names = await RecordingColumnsAsync(connection, transaction, table, cancellationToken);
            if (names.Count == 0) continue;
            var list = string.Join(',', names.Select(QuoteColumn));
            var values = string.Join(',', names.Select(name => name == "track_id" ? "$new" : QuoteColumn(name)));
            await using var copy = new SqliteCommand($"INSERT INTO {table}({list}) SELECT {values} FROM {table} WHERE track_id=$old;", connection, transaction);
            copy.Parameters.AddWithValue("$old", originalId); copy.Parameters.AddWithValue("$new", targetId);
            await copy.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var scope = new SqliteCommand(@"
INSERT INTO personal_genre_scope_lock(scope_type,scope_id,taxon_id,enabled,updated_at_utc)
SELECT scope_type,$new,taxon_id,enabled,updated_at_utc FROM personal_genre_scope_lock WHERE scope_type='track' AND scope_id=$old;", connection, transaction);
        scope.Parameters.AddWithValue("$old", originalId); scope.Parameters.AddWithValue("$new", targetId);
        await scope.ExecuteNonQueryAsync(cancellationToken);
        return targetId;
    }

    private static string QuoteColumn(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static async Task<List<string>> RecordingColumnsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string table, CancellationToken cancellationToken)
    {
        var columns = new List<string>();
        await using var info = new SqliteCommand($"PRAGMA table_info({QuoteColumn(table)});", connection, transaction);
        await using var reader = await info.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) columns.Add(reader.GetString(1));
        return columns;
    }

    private static async Task PartitionFileMetadataAsync(SqliteConnection connection, SqliteTransaction transaction,
        ManifestMove action, long effectiveId, string channel, CancellationToken cancellationToken)
    {
        if (effectiveId == action.TrackId) return;
        await using var partition = new SqliteCommand(@"
UPDATE track_shazam_cache SET track_id=$new,file_path=$path WHERE track_id=$old AND file_path=$oldPath;
UPDATE media_server_track_variant_metadata SET track_id=$new,file_path=$path
WHERE track_id=$old AND audio_variant=$channel AND file_path=$oldPath;", connection, transaction);
        partition.Parameters.AddWithValue("$new", effectiveId); partition.Parameters.AddWithValue("$old", action.TrackId);
        partition.Parameters.AddWithValue("$path", action.NewPath); partition.Parameters.AddWithValue("$oldPath", action.OldPath);
        partition.Parameters.AddWithValue("$channel", channel);
        await partition.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long?> ReadCommittedMembershipAsync(SqliteConnection connection, SqliteTransaction transaction,
        ManifestMove action, long winnerId, CancellationToken cancellationToken)
    {
        await using var read = new SqliteCommand(@"
SELECT t.id FROM audio_file af JOIN track_local tl ON tl.audio_file_id=af.id JOIN track t ON t.id=tl.track_id
JOIN track original ON original.id=$original
WHERE af.id=$audio AND af.path=$path AND af.folder_id=$folder AND af.relative_path=$relative
 AND t.album_id=$winner AND t.tag_album=$album AND t.tag_album_artist IS $artist
 AND t.track_no IS $slot AND t.tag_track_no IS $slot AND t.disc IS $disc AND t.tag_disc IS $disc
 AND t.title=original.title AND t.tag_isrc IS original.tag_isrc
 AND ($split=0 OR t.id<>original.id);", connection, transaction);
        read.Parameters.AddWithValue("$original", action.TrackId); read.Parameters.AddWithValue("$audio", action.AudioFileId);
        read.Parameters.AddWithValue("$path", action.NewPath); read.Parameters.AddWithValue("$folder", action.OwningFolderId);
        read.Parameters.AddWithValue("$relative", action.RelativePath); read.Parameters.AddWithValue("$winner", winnerId);
        read.Parameters.AddWithValue("$album", action.AlbumTitle); read.Parameters.AddWithValue("$artist", action.AlbumArtist);
        read.Parameters.AddWithValue("$slot", (object?)action.AssignedTrackNo ?? DBNull.Value);
        read.Parameters.AddWithValue("$disc", (object?)action.Disc ?? DBNull.Value); read.Parameters.AddWithValue("$split", action.SplitMembership);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var id = reader.GetInt64(0);
        if (await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Committed audio membership is ambiguous.");
        return id;
    }

    private async Task<(bool Any, bool All, IReadOnlyList<ManifestMove> Moves)> ProbeCommittedIndexAsync(
        MergeManifest manifest, CancellationToken cancellationToken)
    {
        var moves = manifest.Moves.ToList();
        var count = 0;
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        for (var i = 0; i < moves.Count; i++)
        {
            var action = moves[i];
            if (!action.AudioFileId.HasValue) continue;
            var id = await ReadCommittedMembershipAsync(connection, transaction, action, manifest.WinnerAlbumId, cancellationToken);
            if (!id.HasValue) continue;
            if (string.IsNullOrWhiteSpace(action.EvidenceAfterTag)
                || !string.Equals(ComputeFileHash(action.NewPath), action.EvidenceAfterTag, StringComparison.Ordinal))
                return (true, false, manifest.Moves);
            count++;
            var recovered = action with { EffectiveTrackId = id, State = "indexed", Completed = true };
            var selected = moves.Where(move => move.TrackId == action.TrackId && move.AudioFileId.HasValue)
                .Select(move => move.AudioFileId!.Value).ToHashSet();
            var check = await ValidateIndexedStateAsync(connection, transaction, recovered, manifest.WinnerAlbumId, cancellationToken, selected);
            if (!check.Valid) return (true, false, manifest.Moves);
            moves[i] = recovered;
        }
        return (count > 0, count == moves.Count && count > 0, moves);
    }

    private MergeManifest CompensateManifestFiles(MergeManifest manifest, ICollection<string> errors)
    {
        var moves = CompensateFiles(manifest, errors);
        var metadataMoves = CompensateFiles(
            manifest with { Moves = manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>() }, errors);
        return manifest with
        {
            Moves = moves,
            WinnerMetadataMoves = metadataMoves,
            Errors = errors.ToList()
        };
    }

    private IReadOnlyList<ManifestMove> CompensateFiles(
        MergeManifest manifest, ICollection<string> errors)
    {
        var moves = manifest.Moves.ToList();
        for (var index = 0; index < moves.Count; index++)
        {
            var action = moves[index];
            var isTagged = string.Equals(action.State, "tagged", StringComparison.Ordinal)
                || string.Equals(action.State, "tagging", StringComparison.Ordinal);
            if (!isTagged
                && !string.Equals(action.State, "moved", StringComparison.Ordinal)
                && !string.Equals(action.State, "indexed", StringComparison.Ordinal))
            {
                continue;
            }

            if (!action.PhysicalSnapshotCaptured)
            {
                errors.Add($"No physical before-image for {action.OldPath}; exact tag restoration is unavailable.");
                continue;
            }

            var destination = Path.GetFullPath(action.NewPath);
            var source = Path.GetFullPath(action.OldPath);
            var taggedPath = isTagged || IOFile.Exists(source) ? source : destination;
            if (!IOFile.Exists(taggedPath))
            {
                continue;
            }

            try
            {
                RestorePhysicalTags(taggedPath, action);
                if (!isTagged && IOFile.Exists(destination) && !IOFile.Exists(source))
                {
                    IOFile.Move(destination, source);
                }

                foreach (var sidecar in action.SidecarPairs ?? Array.Empty<ManifestSidecar>())
                {
                    if (!IOFile.Exists(sidecar.DestinationPath) || IOFile.Exists(sidecar.SourcePath))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(sidecar.SourceHash)
                        || !string.Equals(
                            ComputeFileHash(sidecar.DestinationPath), sidecar.SourceHash, StringComparison.Ordinal))
                    {
                        errors.Add($"Refusing to move an unrelated sidecar back to source: {sidecar.DestinationPath}");
                        continue;
                    }

                    IOFile.Move(sidecar.DestinationPath, sidecar.SourcePath);
                }

                moves[index] = action with { State = "compensated", Completed = false };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Could not restore {action.OldPath}: {ex.Message}");
            }
        }

        return moves;
    }

    /// <summary>
    /// Recognizes an already completed operation when a repeated Apply arrives after the source
    /// edition disappeared. The reviewed fingerprint identifies the operation; the resolved
    /// folder, pair, channel and overlap policy must all agree, and every affected path must
    /// still be owned by that folder.
    /// </summary>
    private async Task<MergeManifest?> FindCompletedForRepeatApplyAsync(
        AlbumMergeRequest request, string fingerprint, CancellationToken cancellationToken)
    {
        var manifest = FindManifestByRequest(
            request,
            completedOnly: true,
            resolvedFolderId: request.FolderId,
            expectedFingerprint: fingerprint,
            requireFolder: false);
        if (manifest == null || !manifest.MigrationCompleted)
        {
            return null;
        }

        if (!manifest.FolderId.HasValue || manifest.FolderId.Value <= 0)
        {
            return null;
        }

        if (request.FolderId.HasValue && request.FolderId.Value != manifest.FolderId.Value)
        {
            return null;
        }

        var folder = (await _repository.GetFoldersAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(candidate => candidate.Id == manifest.FolderId.Value && candidate.Enabled);
        if (folder == null || string.IsNullOrWhiteSpace(folder.RootPath))
        {
            return null;
        }

        return manifest.AffectedFilePaths.Count > 0
            && manifest.AffectedFilePaths.All(path =>
                !string.IsNullOrWhiteSpace(path)
                && LibraryFolderPathSafety.IsSameOrDescendantPath(path, folder.RootPath))
            ? manifest
            : null;
    }

    private MergeManifest? FindManifestByRequest(
        AlbumMergeRequest request,
        bool completedOnly,
        long? resolvedFolderId,
        string? expectedFingerprint = null,
        bool requireFolder = true)
    {
        if (!Directory.Exists(_manifestDirectory))
        {
            return null;
        }

        foreach (var path in Directory.EnumerateFiles(_manifestDirectory, "*.json"))
        {
            MergeManifest? candidate;
            try
            {
                candidate = JsonSerializer.Deserialize<MergeManifest>(
                    IOFile.ReadAllText(path), ManifestJsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }

            if (candidate != null
                && string.Equals(candidate.Phase, PhaseCompleted, StringComparison.Ordinal) == completedOnly
                && candidate.ArtistId == request.ArtistId
                && candidate.WinnerAlbumId == request.WinnerAlbumId
                && candidate.SourceAlbumId == request.SourceAlbumId
                && (!requireFolder || candidate.FolderId == resolvedFolderId)
                && (expectedFingerprint is null
                    || string.Equals(candidate.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
                && string.Equals(candidate.Channel, NormalizeChannel(request.Channel), StringComparison.Ordinal)
                && string.Equals(
                    candidate.OverlapPolicy,
                    NormalizeOverlapPolicy(request.OverlapPolicy),
                    StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private MergeManifest? FindPendingManifest(
        AlbumMergeRequest request, string fingerprint, long? resolvedFolderId)
    {
        if (!Directory.Exists(_manifestDirectory))
        {
            return null;
        }

        foreach (var path in Directory.EnumerateFiles(_manifestDirectory, "*.json"))
        {
            MergeManifest? candidate;
            try
            {
                candidate = JsonSerializer.Deserialize<MergeManifest>(
                    IOFile.ReadAllText(path), ManifestJsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }

            if (candidate != null
                && candidate.Recoverable
                && !string.Equals(candidate.Phase, PhaseCompleted, StringComparison.Ordinal)
                && candidate.ArtistId == request.ArtistId
                && candidate.WinnerAlbumId == request.WinnerAlbumId
                && candidate.SourceAlbumId == request.SourceAlbumId
                && candidate.FolderId == resolvedFolderId
                && string.Equals(candidate.Channel, NormalizeChannel(request.Channel), StringComparison.Ordinal)
                && string.Equals(candidate.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static MergePlan PlanFromJournal(MergeManifest manifest)
        => new(
            manifest.Moves.Select(action => new PlannedMove(
                action.TrackId,
                string.Empty,
                action.AudioFileId,
                action.OldPath,
                action.NewPath,
                action.OwningFolderId,
                action.RelativePath,
                action.AssignedTrackNo,
                action.Disc,
                action.AlbumTitle,
                action.AlbumArtist,
                action.OriginalAlbum,
                action.OriginalAlbumArtist,
                action.OriginalTrackNo,
                action.OriginalDisc,
                action.SourceEvidence,
                (action.SidecarPairs ?? Array.Empty<ManifestSidecar>())
                    .Select(sidecar => new PlannedSidecar(
                        sidecar.SourcePath, sidecar.DestinationPath, sidecar.SourceHash))
                    .ToList(),
                action.PhysicalAlbum,
                action.PhysicalAlbumArtists ?? Array.Empty<string>(),
                action.PhysicalTrack,
                action.PhysicalDisc,
                action.PhysicalSnapshotCaptured,
                action.ExpectedAudioPath,
                action.ExpectedRelativePath,
                action.ExpectedFolderId,
                action.ExpectedSourceAlbumId,
                action.ExpectedTagAlbum,
                action.ExpectedTagAlbumArtist,
                action.ExpectedTrackNo,
                action.ExpectedDisc,
                action.ExpectedAudioFileIds ?? Array.Empty<long>(),
                action.EvidenceAfterTag,
                action.TrackTotal,
                action.DiscTotal,
                action.PhysicalIdentityBefore,
                action.PhysicalTrackTotal,
                action.PhysicalDiscTotal,
                action.PhysicalPicturesBefore,
                action.PhysicalReleaseDate,
                action.PhysicalArtists,
                SplitMembership: action.SplitMembership))
                .ToList(),
            Array.Empty<AlbumMergeOverlap>(),
            Array.Empty<AlbumMergeExclusion>(),
            Array.Empty<string>(),
            manifest.Channel,
            string.Empty,
            manifest.WinnerTitle,
            string.Empty,
            manifest.WinnerArtist,
            null,
            null,
            false,
            string.Empty,
            manifest.AlbumIds ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            (manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>())
                .Select(action => new PlannedMove(
                    action.TrackId,
                    string.Empty,
                    action.AudioFileId,
                    action.OldPath,
                    action.NewPath,
                    action.OwningFolderId,
                    action.RelativePath,
                    action.AssignedTrackNo,
                    action.Disc,
                    action.AlbumTitle,
                    action.AlbumArtist,
                    action.OriginalAlbum,
                    action.OriginalAlbumArtist,
                    action.OriginalTrackNo,
                    action.OriginalDisc,
                    action.SourceEvidence,
                    (action.SidecarPairs ?? Array.Empty<ManifestSidecar>())
                        .Select(sidecar => new PlannedSidecar(
                            sidecar.SourcePath, sidecar.DestinationPath, sidecar.SourceHash))
                        .ToList(),
                    action.PhysicalAlbum,
                    action.PhysicalAlbumArtists ?? Array.Empty<string>(),
                    action.PhysicalTrack,
                    action.PhysicalDisc,
                    action.PhysicalSnapshotCaptured,
                    action.ExpectedAudioPath,
                    action.ExpectedRelativePath,
                    action.ExpectedFolderId,
                    action.ExpectedSourceAlbumId,
                    action.ExpectedTagAlbum,
                    action.ExpectedTagAlbumArtist,
                    action.ExpectedTrackNo,
                    action.ExpectedDisc,
                    action.ExpectedAudioFileIds ?? Array.Empty<long>(),
                    action.EvidenceAfterTag,
                    action.TrackTotal,
                    action.DiscTotal,
                    action.PhysicalIdentityBefore,
                    action.PhysicalTrackTotal,
                    action.PhysicalDiscTotal,
                    action.PhysicalPicturesBefore,
                    action.PhysicalReleaseDate,
                    action.PhysicalArtists,
                    true,
                    action.SplitMembership))
                .ToList(),
            manifest.FolderId);

    private static MergeManifest ToJournal(
        string operationId, AlbumMergeRequest request, MergePlan plan, string fingerprint)
        => new(
            operationId,
            request.ArtistId,
            request.WinnerAlbumId,
            request.SourceAlbumId,
            plan.Channel,
            plan.WinnerTitle,
            plan.WinnerArtist,
            fingerprint,
            DateTimeOffset.UtcNow,
            null,
            plan.Moves.Select(move => new ManifestMove(
                move.TrackId,
                move.AudioFileId,
                move.SourcePath,
                move.DestinationPath,
                move.Sidecars.Select(sidecar => sidecar.DestinationPath).ToList(),
                false,
                move.OwningFolderId,
                move.RelativePath,
                move.AssignedTrackNo,
                move.Disc,
                move.AlbumTitle,
                move.AlbumArtist,
                move.OriginalAlbum,
                move.OriginalAlbumArtist,
                move.OriginalTrackNo,
                move.OriginalDisc,
                move.SourceEvidence,
                move.Sidecars.Select(sidecar =>
                    new ManifestSidecar(
                        sidecar.SourcePath, sidecar.DestinationPath, false, sidecar.SourceHash)).ToList(),
                PhasePlanned,
                move.EvidenceAfterTag,
                move.PhysicalAlbum,
                move.PhysicalAlbumArtists,
                move.PhysicalTrack,
                move.PhysicalDisc,
                move.PhysicalSnapshotCaptured,
                move.ExpectedAudioPath,
                move.ExpectedRelativePath,
                move.ExpectedFolderId,
                move.ExpectedSourceAlbumId,
                move.ExpectedTagAlbum,
                move.ExpectedTagAlbumArtist,
                move.ExpectedTrackNo,
                move.ExpectedDisc,
                move.ExpectedAudioFileIds,
                move.TrackTotal,
                move.DiscTotal,
                move.PhysicalIdentityBefore,
                move.PhysicalTrackTotal,
                move.PhysicalDiscTotal,
                move.PhysicalPicturesBefore,
                move.PhysicalReleaseDate,
                move.PhysicalArtists,
                SplitMembership: move.SplitMembership))
                .ToList(),
            plan.Moves.Select(move => move.DestinationPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            Version: 4,
            Phase: PhasePlanned,
            IndexCommitted: false,
            Recoverable: true,
            OverlapPolicy: plan.OverlapPolicy,
            AlbumIds: plan.AlbumIds,
            FolderId: plan.FolderId ?? request.FolderId,
            FinalPaths: plan.Moves.Select(move => move.DestinationPath)
                .Concat((plan.WinnerMetadataMoves ?? Array.Empty<PlannedMove>()).Select(move => move.SourcePath))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            WinnerMetadataMoves: (plan.WinnerMetadataMoves ?? Array.Empty<PlannedMove>())
                .Select(move => new ManifestMove(
                    move.TrackId,
                    move.AudioFileId,
                    move.SourcePath,
                    move.DestinationPath,
                    move.Sidecars.Select(sidecar => sidecar.DestinationPath).ToList(),
                    false,
                    move.OwningFolderId,
                    move.RelativePath,
                    move.AssignedTrackNo,
                    move.Disc,
                    move.AlbumTitle,
                    move.AlbumArtist,
                    move.OriginalAlbum,
                    move.OriginalAlbumArtist,
                    move.OriginalTrackNo,
                    move.OriginalDisc,
                    move.SourceEvidence,
                    move.Sidecars.Select(sidecar =>
                        new ManifestSidecar(
                            sidecar.SourcePath, sidecar.DestinationPath, false, sidecar.SourceHash)).ToList(),
                    PhasePlanned,
                    move.EvidenceAfterTag,
                    move.PhysicalAlbum,
                    move.PhysicalAlbumArtists,
                    move.PhysicalTrack,
                    move.PhysicalDisc,
                    move.PhysicalSnapshotCaptured,
                    move.ExpectedAudioPath,
                    move.ExpectedRelativePath,
                    move.ExpectedFolderId,
                    move.ExpectedSourceAlbumId,
                    move.ExpectedTagAlbum,
                    move.ExpectedTagAlbumArtist,
                    move.ExpectedTrackNo,
                    move.ExpectedDisc,
                    move.ExpectedAudioFileIds,
                    move.TrackTotal,
                    move.DiscTotal,
                    move.PhysicalIdentityBefore,
                    move.PhysicalTrackTotal,
                    move.PhysicalDiscTotal,
                    move.PhysicalPicturesBefore,
                    move.PhysicalReleaseDate,
                    move.PhysicalArtists,
                    true))
                .ToList());

    private static AlbumMergeApplyResult ToResult(MergeManifest manifest)
        => new(
            manifest.OperationId,
            manifest.MigrationCompleted,
            manifest.Moves.Count(move =>
                string.Equals(move.State, "moved", StringComparison.Ordinal)
                || string.Equals(move.State, "indexed", StringComparison.Ordinal)),
            manifest.Moves.Sum(move =>
                (move.SidecarPairs ?? Array.Empty<ManifestSidecar>()).Count(sidecar => sidecar.Completed)),
            manifest.Moves.Count(move => string.Equals(move.State, "indexed", StringComparison.Ordinal)),
            manifest.AffectedFilePaths,
            manifest.EnhancementJobIds,
            manifest.Errors,
            manifest.EnhancementJobIds.Count > 0,
            manifest.MigrationCompleted,
            string.IsNullOrWhiteSpace(manifest.Phase)
                ? (manifest.MigrationCompleted ? PhaseCompleted : PhaseRecoveryRequired)
                : manifest.Phase,
            manifest.Recoverable);

    // ---------------------------------------------------------------------
    // Pure helpers (exposed to regression tests)
    // ---------------------------------------------------------------------

    internal static string NormalizeTitleKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().ToLowerInvariant()
            .Replace("(", " ").Replace(")", " ")
            .Replace("[", " ").Replace("]", " ")
            .Replace("{", " ").Replace("}", " ");
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized, @"\bfeat\.?\b|\bft\.?\b", " ",
            System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(250));
        normalized = new string(normalized
            .Select(character => char.IsLetterOrDigit(character) ? character : ' ')
            .ToArray());
        normalized = string.Join(' ', normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (var suffix in new[] { " single version", " ep version", " single", " ep" })
        {
            if (normalized.EndsWith(suffix, StringComparison.Ordinal))
            {
                normalized = normalized[..^suffix.Length].TrimEnd();
            }
        }

        return normalized;
    }

    internal static bool AreLikelyEditions(string firstCore, string secondCore)
    {
        if (string.IsNullOrWhiteSpace(firstCore) || string.IsNullOrWhiteSpace(secondCore))
        {
            return false;
        }

        if (string.Equals(firstCore, secondCore, StringComparison.Ordinal))
        {
            return true;
        }

        var (shorter, longer) = string.CompareOrdinal(firstCore, secondCore) <= 0
            ? (firstCore, secondCore)
            : (secondCore, firstCore);
        if (!longer.StartsWith(shorter + " ", StringComparison.Ordinal))
        {
            return false;
        }

        var extraWords = longer[(shorter.Length + 1)..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return extraWords is > 0 and <= 4;
    }

    internal static (long? AlbumId, string Reason) RecommendWinner(
        AlbumEditionOption first, AlbumEditionOption second)
    {
        var recommendation = RecommendWinnerIndex(first.OfficialTrackCount, second.OfficialTrackCount);
        if (recommendation == 1)
        {
            return (first.AlbumId, $"{first.Title} has {first.OfficialTrackCount} official tracks versus "
                + $"{second.OfficialTrackCount ?? 0} in {second.Title}.");
        }

        if (recommendation == -1)
        {
            return (second.AlbumId, $"{second.Title} has {second.OfficialTrackCount} official tracks versus "
                + $"{first.OfficialTrackCount ?? 0} in {first.Title}.");
        }

        return (null, "Official track totals are missing or tied; choose the edition to keep.");
    }

    /// <summary>1 = first edition, -1 = second edition, null = tied or unknown.</summary>
    internal static int? RecommendWinnerIndex(int? firstCount, int? secondCount)
    {
        if (!firstCount.HasValue && !secondCount.HasValue)
        {
            return null;
        }

        if (firstCount.GetValueOrDefault() == secondCount.GetValueOrDefault())
        {
            return null;
        }

        return firstCount.GetValueOrDefault() > secondCount.GetValueOrDefault() ? 1 : -1;
    }

    internal static string? BuildIdentityKey(
        TrackDto track, TrackSourceLinksDto? links, string? tagIsrc = null)
    {
        // track_source enforces UNIQUE(source, source_id), so two editions cannot both own
        // the same provider ISRC row. The tag-level ISRC is the reliable overlap signal.
        var isrc = !string.IsNullOrWhiteSpace(tagIsrc) ? tagIsrc : links?.Isrc;
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            return "isrc:" + NormalizeTitleKey(isrc);
        }

        if (!string.IsNullOrWhiteSpace(links?.SpotifyTrackId))
        {
            return "spotify:" + links!.SpotifyTrackId!.Trim();
        }

        if (!string.IsNullOrWhiteSpace(links?.DeezerTrackId))
        {
            return "deezer:" + links!.DeezerTrackId!.Trim();
        }

        if (!string.IsNullOrWhiteSpace(links?.AppleTrackId))
        {
            return "apple:" + links!.AppleTrackId!.Trim();
        }

        var title = NormalizeTitleKey(track.Title);
        return title.Length == 0 ? null : "title:" + title;
    }

    internal static bool TryResolveChannel(AlbumTrackAudioInfoDto file, out string channel)
    {
        channel = AudioVariantResolver.ResolveAudioVariant(
            file.AudioVariant, file.Channels, file.FilePath, file.Codec, file.Extension);
        return file.Channels.HasValue
            || !string.IsNullOrWhiteSpace(file.Codec)
            || !string.IsNullOrWhiteSpace(file.Extension)
            || !string.IsNullOrWhiteSpace(file.FilePath);
    }

    internal static string NormalizeChannel(string? channel)
    {
        var normalized = (channel ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            AtmosChannel => AtmosChannel,
            StereoChannel => StereoChannel,
            _ => string.Empty
        };
    }

    internal static string NormalizeOverlapPolicy(string? policy)
        => string.Equals(policy, SkipLoserOverlaps, StringComparison.OrdinalIgnoreCase)
            ? SkipLoserOverlaps
            : KeepBothOverlaps;

    // ---------------------------------------------------------------------
    // Internals
    // ---------------------------------------------------------------------

    private void EnsureConfigured()
    {
        if (!_repository.IsConfigured || string.IsNullOrWhiteSpace(_connectionString))
        {
            throw new InvalidOperationException("Library DB not configured.");
        }
    }

    private void NormalizeRequest(AlbumMergeRequest request, out string channel, out string overlapPolicy)
    {
        if (request.ArtistId <= 0 || request.WinnerAlbumId <= 0 || request.SourceAlbumId <= 0)
        {
            throw new InvalidOperationException("Artist and both album editions are required.");
        }

        channel = NormalizeChannel(request.Channel);
        if (channel.Length == 0)
        {
            throw new InvalidOperationException("Choose a valid audio channel (stereo or atmos).");
        }

        overlapPolicy = NormalizeOverlapPolicy(request.OverlapPolicy);
    }

    private async Task<IReadOnlyDictionary<string, int>> LoadOfficialCountsAsync(
        long artistId, CancellationToken cancellationToken)
    {
        if (_officialCountsOverride != null)
        {
            return await _officialCountsOverride(artistId, cancellationToken);
        }

        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (artistId <= 0)
        {
            return result;
        }

        var spotifyId = await _repository.GetArtistSourceIdAsync(artistId, "spotify", cancellationToken);
        if (string.IsNullOrWhiteSpace(spotifyId))
        {
            return result;
        }

        var artist = await _repository.GetArtistAsync(artistId, cancellationToken);
        var page = await _spotifyArtists.TryGetCachedArtistPageAsync(
            spotifyId, artist?.Name ?? string.Empty, allowStale: true, cancellationToken);
        if (page == null)
        {
            return result;
        }

        foreach (var album in page.Albums ?? new List<SpotifyAlbum>())
        {
            var key = NormalizeTitleKey(album.Name);
            if (key.Length > 0 && album.TotalTracks > 0 && !result.ContainsKey(key))
            {
                result[key] = album.TotalTracks;
            }
        }

        return result;
    }

    private static AlbumLoad ScopeAlbumFiles(AlbumLoad album, long? folderId, IReadOnlyList<FolderDto> folders)
    {
        IReadOnlyDictionary<long, IReadOnlyList<AlbumTrackAudioInfoDto>> Filter(
            IReadOnlyDictionary<long, IReadOnlyList<AlbumTrackAudioInfoDto>> rows)
            => rows.Select(pair => new KeyValuePair<long, IReadOnlyList<AlbumTrackAudioInfoDto>>(pair.Key,
                pair.Value.Where(file => folderId.HasValue && ResolveOwningFolder(file.FilePath!, folders)?.Id == folderId).ToList()))
                .Where(pair => pair.Value.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Value);
        return album with { EligibleFiles = Filter(album.EligibleFiles), OtherChannelFiles = Filter(album.OtherChannelFiles) };
    }

    private async Task<AlbumLoad> LoadAlbumAsync(
        long albumId,
        string channel,
        IReadOnlyList<FolderDto> enabledFolders,
        CancellationToken cancellationToken)
    {
        var album = await _repository.GetAlbumAsync(albumId, cancellationToken)
            ?? throw new InvalidOperationException($"Album {albumId} was not found.");
        var tracks = await _repository.GetAlbumTracksAsync(albumId, cancellationToken);
        var variants = await _repository.GetAlbumTrackAudioVariantsAsync(albumId, cancellationToken);
        var links = await _repository.GetAlbumTrackSourceLinksAsync(albumId, cancellationToken);
        var isrcByTrack = new Dictionary<long, string>();
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, tag_isrc FROM track WHERE album_id = $albumId AND tag_isrc IS NOT NULL";
            command.Parameters.AddWithValue("$albumId", albumId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                isrcByTrack[reader.GetInt64(0)] = reader.GetString(1);
            }
        }

        var eligible = new Dictionary<long, IReadOnlyList<AlbumTrackAudioInfoDto>>();
        var other = new Dictionary<long, IReadOnlyList<AlbumTrackAudioInfoDto>>();
        foreach (var track in tracks)
        {
            var files = variants.GetValueOrDefault(track.Id) ?? Array.Empty<AlbumTrackAudioInfoDto>();
            var matching = new List<AlbumTrackAudioInfoDto>();
            var excluded = new List<AlbumTrackAudioInfoDto>();
            foreach (var file in files)
            {
                if (string.IsNullOrWhiteSpace(file.FilePath)
                    || !IsInsideEnabledFolder(file.FilePath, enabledFolders))
                {
                    continue;
                }

                if (TryResolveChannel(file, out var resolved)
                    && string.Equals(resolved, channel, StringComparison.Ordinal))
                {
                    matching.Add(file);
                }
                else
                {
                    excluded.Add(file);
                }
            }

            if (matching.Count > 0)
            {
                eligible[track.Id] = matching
                    .OrderByDescending(file => file.QualityRank ?? int.MinValue)
                    .ToList();
            }

            if (excluded.Count > 0)
            {
                other[track.Id] = excluded;
            }
        }

        return new AlbumLoad(album, tracks.ToDictionary(track => track.Id), eligible, other, links, isrcByTrack);
    }

    private static string? ResolveWinnerDirectory(
        AlbumLoad winner,
        AlbumLoad source,
        IReadOnlyList<FolderDto> enabledFolders)
    {
        var winnerFile = winner.EligibleFiles.Values
            .SelectMany(files => files)
            .FirstOrDefault(file => IOFile.Exists(file.FilePath ?? string.Empty));
        if (winnerFile != null)
        {
            return Path.GetDirectoryName(Path.GetFullPath(winnerFile.FilePath!));
        }

        var sourceFile = source.EligibleFiles.Values
            .SelectMany(files => files)
            .FirstOrDefault(file => IOFile.Exists(file.FilePath ?? string.Empty));
        if (sourceFile == null)
        {
            return null;
        }

        var sourcePath = Path.GetFullPath(sourceFile.FilePath!);
        var sourceDirectory = Path.GetDirectoryName(sourcePath);
        var artistDirectory = string.IsNullOrWhiteSpace(sourceDirectory)
            ? null
            : Path.GetDirectoryName(sourceDirectory);
        if (string.IsNullOrWhiteSpace(artistDirectory))
        {
            return null;
        }

        var folder = enabledFolders.FirstOrDefault(candidate =>
            LibraryFolderPathSafety.IsSameOrDescendantPath(sourcePath, candidate.RootPath));
        if (folder == null)
        {
            return null;
        }

        var candidatePath = Path.Combine(artistDirectory, SanitizeFolderName(winner.Album.Title));
        return LibraryFolderPathSafety.IsSameOrDescendantPath(candidatePath, folder.RootPath)
            ? candidatePath
            : null;
    }

    private static bool IsInsideEnabledFolder(string path, IReadOnlyList<FolderDto> folders)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            return folders.Any(folder => LibraryFolderPathSafety.IsSameOrDescendantPath(full, folder.RootPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string SanitizeFolderName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(character => invalid.Contains(character) ? ' ' : character).ToArray());
        return string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string BuildAvailablePath(string destination)
    {
        if (!IOFile.Exists(destination))
        {
            return destination;
        }

        var directory = Path.GetDirectoryName(destination) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        for (var attempt = 2; ; attempt++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({attempt}){extension}");
            if (!IOFile.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Sidecars are every lyric/transcript file whose name begins with the audio stem,
    /// including language/format suffixes such as "03 - Track 3.en.lrc".
    /// </summary>
    private static IEnumerable<string> EnumerateSidecars(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
        {
            yield break;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(audioPath));
        var stem = Path.GetFileNameWithoutExtension(audioPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(stem) || !Directory.Exists(directory))
        {
            yield break;
        }

        foreach (var candidate in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(candidate);
            if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
                || !SidecarExtensions.Any(extension =>
                    name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            yield return candidate;
        }
    }

    /// <summary>
    /// Maps each sidecar to the reviewed destination stem while preserving its suffix.
    /// "03 - Track 3.en.lrc" follows "03 - Track 3 (2).wav" as "03 - Track 3 (2).en.lrc".
    /// </summary>
    private static IReadOnlyList<PlannedSidecar> BuildSidecarPairs(string sourcePath, string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return Array.Empty<PlannedSidecar>();
        }

        var sourceStem = Path.GetFileNameWithoutExtension(sourcePath);
        var destinationStem = Path.GetFileNameWithoutExtension(destinationPath);
        var destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(destinationPath)) ?? string.Empty;
        return EnumerateSidecars(sourcePath)
            .Select(source =>
            {
                var suffix = Path.GetFileName(source)[sourceStem.Length..];
                return new PlannedSidecar(
                    source,
                    Path.Combine(destinationDirectory, destinationStem + suffix),
                    ComputeFileHash(source));
            })
            .ToList();
    }

    private static void WriteAlbumIdentity(
        string path,
        string albumTitle,
        string albumArtist,
        int? trackNo,
        int? disc,
        IReadOnlyDictionary<string, string>? albumIds,
        int trackTotal = 0,
        int discTotal = 0,
        Action? afterTagFieldsSaved = null)
    {
        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Album = albumTitle ?? string.Empty;
            file.Tag.AlbumArtists = string.IsNullOrWhiteSpace(albumArtist)
                ? Array.Empty<string>() : new[] { albumArtist };
            // Explicitly clear zero/unset numbering instead of leaving stale positive values.
            file.Tag.Track = trackNo is > 0 ? (uint)trackNo.Value : 0;
            file.Tag.Disc = disc is > 0 ? (uint)disc.Value : 0;
            if (trackTotal > 0)
            {
                file.Tag.TrackCount = (uint)trackTotal;
            }

            if (discTotal > 0)
            {
                file.Tag.DiscCount = (uint)discTotal;
            }

            file.Save();
        }

        afterTagFieldsSaved?.Invoke();
        foreach (var (provider, value) in albumIds ?? new Dictionary<string, string>())
        {
            LocalAutoTagRunner.WriteReviewedAlbumIdentity(path, provider, value);
        }
    }

    private static async Task<string?> ReadAudioFilePathAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long audioFileId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT path FROM audio_file WHERE id = $id;";
        command.Parameters.AddWithValue("$id", audioFileId);
        return (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) as string;
    }

    /// <summary>
    /// Relocates the indexed row together: path, relative path and owning folder move as one
    /// short transaction. The WHERE clause revalidates ownership, and the caller asserts one
    /// affected row so a stale or missing row is never reported as success.
    /// </summary>
    private static async Task<int> RelocateAudioRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long audioFileId,
        long trackId,
        string oldPath,
        string newPath,
        long owningFolderId,
        string relativePath,
        long winnerAlbumId,
        string albumTitle,
        string albumArtist,
        int? trackNo,
        int? disc,
        long expectedFolderId,
        string expectedRelativePath,
        long expectedSourceAlbumId,
        string expectedTagAlbum,
        string? expectedTagAlbumArtist,
        int? expectedTrackNo,
        int? expectedDisc,
        CancellationToken cancellationToken)
    {
        await using var relocate = connection.CreateCommand();
        relocate.Transaction = transaction;
        relocate.CommandText = @"
UPDATE audio_file
SET path = $path, relative_path = $relative, folder_id = $folder, updated_at = CURRENT_TIMESTAMP
WHERE id = $id AND path = $old AND relative_path = $expectedRelative AND folder_id = $expectedFolder;";
        relocate.Parameters.AddWithValue("$path", newPath);
        relocate.Parameters.AddWithValue("$relative", relativePath);
        relocate.Parameters.AddWithValue("$folder", owningFolderId);
        relocate.Parameters.AddWithValue("$id", audioFileId);
        relocate.Parameters.AddWithValue("$old", oldPath);
        relocate.Parameters.AddWithValue("$expectedRelative", expectedRelativePath);
        relocate.Parameters.AddWithValue("$expectedFolder", expectedFolderId);
        var affected = await relocate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected != 1)
        {
            return affected;
        }

        await using var shazam = connection.CreateCommand();
        shazam.Transaction = transaction;
        shazam.CommandText = @"
UPDATE track_shazam_cache
SET file_path = $path
WHERE file_path IS NOT NULL AND file_path = $old;";
        shazam.Parameters.AddWithValue("$path", newPath);
        shazam.Parameters.AddWithValue("$old", oldPath);
        await shazam.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var repoint = connection.CreateCommand();
        repoint.Transaction = transaction;
        repoint.CommandText = @"
UPDATE track
SET album_id = $albumId,
    tag_album = $album,
    tag_album_artist = $albumArtist,
    track_no = COALESCE($trackNo, track_no),
    tag_track_no = COALESCE($trackNo, tag_track_no),
    disc = COALESCE($disc, disc),
    tag_disc = COALESCE($disc, tag_disc),
    updated_at = CURRENT_TIMESTAMP
WHERE id = $id AND album_id = $expectedAlbum AND tag_album = $expectedTagAlbum
  AND tag_album_artist IS $expectedTagArtist
  AND track_no IS $expectedTrackNo AND tag_track_no IS $expectedTagTrackNo
  AND disc IS $expectedDisc AND tag_disc IS $expectedTagDisc;";
        repoint.Parameters.AddWithValue("$albumId", winnerAlbumId);
        repoint.Parameters.AddWithValue("$album", albumTitle);
        repoint.Parameters.AddWithValue("$albumArtist", albumArtist);
        repoint.Parameters.AddWithValue("$trackNo", (object?)trackNo ?? DBNull.Value);
        repoint.Parameters.AddWithValue("$disc", (object?)disc ?? DBNull.Value);
        repoint.Parameters.AddWithValue("$id", trackId);
        repoint.Parameters.AddWithValue("$expectedAlbum", expectedSourceAlbumId);
        repoint.Parameters.AddWithValue("$expectedTagAlbum", expectedTagAlbum);
        repoint.Parameters.AddWithValue("$expectedTagArtist", (object?)expectedTagAlbumArtist ?? DBNull.Value);
        repoint.Parameters.AddWithValue("$expectedTrackNo", (object?)expectedTrackNo ?? DBNull.Value);
        repoint.Parameters.AddWithValue("$expectedTagTrackNo", (object?)expectedTrackNo ?? DBNull.Value);
        repoint.Parameters.AddWithValue("$expectedDisc", (object?)expectedDisc ?? DBNull.Value);
        repoint.Parameters.AddWithValue("$expectedTagDisc", (object?)expectedDisc ?? DBNull.Value);
        var repointed = await repoint.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return repointed == 1 ? 1 : 0;
    }

    private static int NormalizeDisc(int? disc) => disc is > 0 ? disc.Value : 1;

    /// <summary>Spotify album IDs are case-sensitive; other providers use their own conventions.</summary>
    private static bool AlbumIdentityValueEquals(string provider, string left, string right)
        => string.Equals(provider, "spotify", StringComparison.OrdinalIgnoreCase)
            ? string.Equals(left.Trim(), right.Trim(), StringComparison.Ordinal)
            : string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string ComputeRelativePath(string rootPath, string filePath)
    {
        var normalizedRoot = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(filePath);
        var relative = full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
            ? full[normalizedRoot.Length..]
            : Path.GetFileName(full);
        return relative.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
    }

    private async Task<IReadOnlyList<string>> SubmitEnhancementAsync(
        MergeManifest manifest,
        CancellationToken cancellationToken,
        ICollection<string> errors)
    {
        if (_enhancementLauncher == null || manifest.AffectedFilePaths.Count == 0)
        {
            return Array.Empty<string>();
        }

        try
        {
            return await _enhancementLauncher.StartForAlbumMergeAsync(
                manifest.AffectedFilePaths,
                manifest.WinnerTitle,
                manifest.WinnerArtist,
                cancellationToken,
                errors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Album merge enhancement submission failed for {OperationId}", manifest.OperationId);
            errors.Add($"Enhancement could not be submitted: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Fingerprints every reviewed, action-affecting field: identities, exact paths, owning
    /// folders, assigned numbers, intended tags, sidecar pairs, overlaps and the evidence of
    /// the source files and rows that produced the plan. A stale review is therefore rejected
    /// even when no path changed.
    /// </summary>
    private static string ComputeFingerprint(AlbumMergeRequest request, MergePlan plan)
    {
        var builder = new StringBuilder();
        builder.Append(request.ArtistId).Append('|').Append(request.WinnerAlbumId).Append('|')
            .Append(request.SourceAlbumId).Append('|').Append(plan.Channel).Append('|')
            .Append(plan.OverlapPolicy).Append('|').Append(request.FolderId).Append('|').Append(plan.WinnerTitle).Append('|')
            .Append(plan.WinnerArtist).Append('|').Append(plan.RowStateEvidence).Append('|')
            .Append(JsonSerializer.Serialize(plan.AlbumIds.OrderBy(pair => pair.Key, StringComparer.Ordinal))).Append('\n');
        foreach (var move in plan.Moves.Concat(plan.WinnerMetadataMoves ?? Array.Empty<PlannedMove>()).OrderBy(move => move.TrackId).ThenBy(move => move.SourcePath, StringComparer.Ordinal))
        {
            builder.Append(move.MetadataOnly ? "metadata:" : "move:").Append(move.TrackId).Append(':').Append(move.AudioFileId).Append(':')
                .Append(move.SourcePath).Append(':').Append(move.DestinationPath).Append(':')
                .Append(move.OwningFolderId).Append(':').Append(move.RelativePath).Append(':')
                .Append(move.AssignedTrackNo).Append(':').Append(move.Disc).Append(':')
                .Append(move.AlbumTitle).Append(':').Append(move.AlbumArtist).Append(':')
                .Append(move.SourceEvidence).Append(':').Append(move.SplitMembership).Append(':')
                .Append(string.Join(',', move.ExpectedAudioFileIds.OrderBy(id => id))).Append(':')
                .Append(move.TrackTotal).Append(':').Append(move.DiscTotal).Append('\n');
            foreach (var sidecar in move.Sidecars.OrderBy(sidecar => sidecar.SourcePath, StringComparer.Ordinal))
            {
                builder.Append("sidecar:").Append(sidecar.SourcePath).Append(':')
                    .Append(sidecar.DestinationPath).Append(':')
                    .Append(sidecar.SourceHash).Append('\n');
            }
        }

        foreach (var overlap in plan.Overlaps.OrderBy(overlap => overlap.TrackId))
        {
            builder.Append("overlap:").Append(overlap.TrackId).Append(':')
                .Append(overlap.SourcePath).Append(':').Append(overlap.WinnerPath).Append(':')
                .Append(overlap.Resolution).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))
            .ToLowerInvariant();
    }

    private sealed record OriginalTrackState(
        string Album, string? AlbumArtist, int? TrackNo, int? Disc, string Version);

    private async Task<IReadOnlyDictionary<long, OriginalTrackState>> LoadOriginalTrackStateAsync(
        IReadOnlyList<long> trackIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, OriginalTrackState>();
        if (trackIds.Count == 0)
        {
            return result;
        }

        var placeholders = string.Join(", ", trackIds.Select((_, index) => $"$id{index}"));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
SELECT id, tag_album, tag_album_artist, tag_track_no, tag_disc, updated_at
FROM track WHERE id IN ({placeholders});";
        for (var index = 0; index < trackIds.Count; index++)
        {
            command.Parameters.AddWithValue($"$id{index}", trackIds[index]);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetInt64(0)] = new OriginalTrackState(
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? string.Empty : reader.GetString(5));
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<string, string>> LoadAlbumIdentityValuesAsync(
        long albumId, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT source, source_id FROM album_source WHERE album_id = $id;";
        command.Parameters.AddWithValue("$id", albumId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var provider = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var value = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(value))
            {
                result[AlbumIdentity.NormalizeProviderId(provider)] = value.Trim();
            }
        }

        return result;
    }

    private sealed record ValidatedTargetTracklist(
        IReadOnlyList<SpotifyTrackSummary> Tracks,
        int? TrackTotal,
        int? DiscTotal,
        bool ProviderEvidenceExpected,
        string? FailureReason)
    {
        public bool HasProviderEvidence => Tracks.Count > 0;
    }

    /// <summary>
    /// Reads the kept edition's validated tracklist from the catalogue. Winner local rows
    /// are never used to fill a missing position. A confirmed Spotify album ID is required;
    /// when one exists but the catalogue cannot supply the tracklist, the caller blocks.
    /// </summary>
    private async Task<ValidatedTargetTracklist> LoadValidatedTracklistAsync(
        IReadOnlyDictionary<string, string> winnerAlbumIds, CancellationToken cancellationToken)
    {
        var spotifyKey = AlbumIdentity.NormalizeProviderId("spotify");
        if ((_spotifyPathfinder is null && _validatedTracklistLoader is null)
            || !winnerAlbumIds.TryGetValue(spotifyKey, out var albumId)
            || string.IsNullOrWhiteSpace(albumId))
        {
            return new ValidatedTargetTracklist(
                Array.Empty<SpotifyTrackSummary>(), null, null, false, null);
        }

        try
        {
            var tracks = _validatedTracklistLoader is not null
                ? await _validatedTracklistLoader(albumId.Trim(), cancellationToken).ConfigureAwait(false)
                : await _spotifyPathfinder!.FetchAlbumTracksAsync(albumId.Trim(), cancellationToken)
                    .ConfigureAwait(false);
            if (tracks is null || tracks.Count == 0)
            {
                return new ValidatedTargetTracklist(
                    Array.Empty<SpotifyTrackSummary>(), null, null, true,
                    "the catalogue returned no tracklist for the kept edition");
            }

            var trackTotal = tracks.Select(track => track.TrackTotal).FirstOrDefault(total => total is > 0);
            var discTotal = tracks.Where(track => track.DiscNumber is > 0)
                .Select(track => track.DiscNumber!.Value).DefaultIfEmpty(0).Max();
            return new ValidatedTargetTracklist(
                tracks, trackTotal, discTotal > 0 ? discTotal : null, true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ValidatedTargetTracklist(
                Array.Empty<SpotifyTrackSummary>(), null, null, true, ex.Message);
        }
    }

    private static IEnumerable<string> RecordingIdentityKeys(
        string? isrc, string? spotifyTrackId)
    {
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            yield return isrc.Trim();
        }

        if (!string.IsNullOrWhiteSpace(spotifyTrackId))
        {
            yield return spotifyTrackId.Trim();
        }
    }

    private static Dictionary<string, List<SpotifyTrackSummary>> BuildTargetKeyIndex(
        IReadOnlyList<SpotifyTrackSummary> tracks)
    {
        var index = new Dictionary<string, List<SpotifyTrackSummary>>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
        {
            foreach (var key in RecordingIdentityKeys(track.Isrc, track.Id))
            {
                if (!index.TryGetValue(key, out var matches))
                {
                    matches = new List<SpotifyTrackSummary>();
                    index[key] = matches;
                }

                if (!matches.Contains(track))
                {
                    matches.Add(track);
                }
            }
        }

        return index;
    }

    private static SpotifyTrackSummary? ResolveUniqueTarget(
        string? isrc,
        string? spotifyTrackId,
        IReadOnlyDictionary<string, List<SpotifyTrackSummary>> targetByKey,
        string title,
        ICollection<string> blockers)
    {
        var keys = RecordingIdentityKeys(isrc, spotifyTrackId)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var matches = keys
            .SelectMany(key => targetByKey.TryGetValue(key, out var found)
                ? found : Enumerable.Empty<SpotifyTrackSummary>())
            .Distinct().ToList();
        if (matches.Count == 0)
        {
            blockers.Add(
                $"'{title}' has no unambiguous position in the validated kept-edition tracklist; "
                + "no target slot was invented for it.");
            return null;
        }

        var slots = matches
            .Select(match => (Disc: match.DiscNumber is > 0 ? match.DiscNumber.Value : 1,
                Track: match.TrackNumber ?? 0))
            .Distinct().ToList();
        if (slots.Count != 1 || slots[0].Track <= 0)
        {
            blockers.Add(
                $"'{title}' matches {matches.Count} kept-edition recordings with conflicting or missing positions; "
                + "the target slot is ambiguous.");
            return null;
        }

        return matches[0];
    }

    private sealed record ExpectedAudioRow(string RelativePath, long FolderId);

    private async Task<IReadOnlyDictionary<long, ExpectedAudioRow>> LoadExpectedAudioRowsAsync(
        IReadOnlyList<long> audioFileIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, ExpectedAudioRow>();
        if (audioFileIds.Count == 0)
        {
            return result;
        }

        var placeholders = string.Join(", ", audioFileIds.Select((_, index) => $"$id{index}"));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
SELECT id, relative_path, folder_id FROM audio_file WHERE id IN ({placeholders});";
        for (var index = 0; index < audioFileIds.Count; index++)
        {
            command.Parameters.AddWithValue($"$id{index}", audioFileIds[index]);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result[reader.GetInt64(0)] = new ExpectedAudioRow(
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                reader.GetInt64(2));
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyList<long>>> LoadTrackLinksAsync(
        IReadOnlyList<long> trackIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<long, List<long>>();
        if (trackIds.Count == 0)
        {
            return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<long>)pair.Value);
        }

        var placeholders = string.Join(", ", trackIds.Select((_, index) => $"$id{index}"));
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
SELECT track_id, audio_file_id FROM track_local WHERE track_id IN ({placeholders});";
        for (var index = 0; index < trackIds.Count; index++)
        {
            command.Parameters.AddWithValue($"$id{index}", trackIds[index]);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var trackId = reader.GetInt64(0);
            if (!result.TryGetValue(trackId, out var list))
            {
                list = new List<long>();
                result[trackId] = list;
            }

            list.Add(reader.GetInt64(1));
        }

        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<long>)pair.Value);
    }

    private static FolderDto? ResolveOwningFolder(string path, IReadOnlyList<FolderDto> folders)
    {
        var matches = folders
            .Where(folder => LibraryFolderPathSafety.IsSameOrDescendantPath(path, folder.RootPath))
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        var longest = matches.Max(folder => folder.RootPath.Length);
        var owners = matches
            .Where(folder => folder.RootPath.Length == longest)
            .ToList();
        // Overlapping roots with the same length are ambiguous: refuse rather than pick one.
        return owners.Count == 1 ? owners[0] : null;
    }

    private static string ComputeFileHash(string path)
    {
        try
        {
            if (!IOFile.Exists(path))
            {
                return string.Empty;
            }

            using var stream = IOFile.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private sealed record PhysicalPictureBefore(
        string Mime,
        string Description,
        int Type,
        string Sha256,
        int Length,
        string DataBase64);

    private sealed record PhysicalTagSnapshot(
        string Album,
        IReadOnlyList<string> AlbumArtists,
        int Track,
        int Disc,
        IReadOnlyDictionary<string, string> Identity,
        int TrackTotal,
        int DiscTotal,
        bool Captured,
        IReadOnlyList<PhysicalPictureBefore> PicturesBefore,
        string PhysicalPicturesBefore,
        string ReleaseDate,
        string Artists);

    private static readonly JsonSerializerOptions PictureJsonOptions = new(JsonSerializerDefaults.Web);

    private static IReadOnlyList<PhysicalPictureBefore> CapturePictureBeforeImages(TagLib.File file)
    {
        var pictures = new List<PhysicalPictureBefore>();
        foreach (var picture in file.Tag.Pictures ?? Array.Empty<TagLib.IPicture>())
        {
            if (picture?.Data?.Data is not { Length: > 0 } bytes)
            {
                continue;
            }

            pictures.Add(new PhysicalPictureBefore(
                picture.MimeType ?? string.Empty,
                picture.Description ?? string.Empty,
                (int)picture.Type,
                Convert.ToHexString(SHA256.HashData(bytes)),
                bytes.Length,
                Convert.ToBase64String(bytes)));
        }

        return pictures;
    }

    private static PhysicalTagSnapshot CapturePhysicalTags(
        string path, IReadOnlyDictionary<string, string> albumIds)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            var identity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var provider in albumIds.Keys)
            {
                foreach (var name in LocalAutoTagRunner.IdentityRawNames(provider, ProviderIdentityField.AlbumId))
                {
                    var value = LocalAutoTagRunner.ReadRawIdentityValue(path, name);
                    // Empty is an explicit absence before-image: compensation must remove
                    // fields introduced by this operation as well as restore old aliases.
                    identity[name] = value ?? string.Empty;
                }
            }

            var pictures = CapturePictureBeforeImages(file);
            return new PhysicalTagSnapshot(
                file.Tag.Album ?? string.Empty,
                (file.Tag.AlbumArtists ?? Array.Empty<string>())
                    .Where(artist => !string.IsNullOrEmpty(artist)).ToList(),
                (int)file.Tag.Track,
                (int)file.Tag.Disc,
                identity,
                (int)file.Tag.TrackCount,
                (int)file.Tag.DiscCount,
                true,
                pictures,
                JsonSerializer.Serialize(pictures, PictureJsonOptions),
                file.Tag.Year is > 0 ? file.Tag.Year.ToString(CultureInfo.InvariantCulture) : string.Empty,
                string.Join(" / ", (file.Tag.Performers ?? Array.Empty<string>())
                    .Where(artist => !string.IsNullOrEmpty(artist))));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PhysicalTagSnapshot(
                string.Empty, Array.Empty<string>(), 0, 0,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), 0, 0, false,
                Array.Empty<PhysicalPictureBefore>(), "[]", string.Empty, string.Empty);
        }
    }

    private static void RestorePhysicalTags(string path, ManifestMove action)
    {
        if (!action.PhysicalSnapshotCaptured)
        {
            throw new InvalidOperationException(
                "No trustworthy physical before-image was captured for this file; tag restoration is unavailable.");
        }

        // Native identity backends may also rewrite standard fields while saving. Restore
        // those identities first, then make the captured physical fields the final save.
        LocalAutoTagRunner.RestoreRawIdentityValues(path, action.PhysicalIdentityBefore);
        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Album = action.PhysicalAlbum;
            file.Tag.AlbumArtists = (action.PhysicalAlbumArtists ?? Array.Empty<string>()).ToArray();
            // Explicitly clear zero/unset numbering instead of applying the positive-only target writer.
            file.Tag.Track = (uint)Math.Max(0, action.PhysicalTrack);
            file.Tag.Disc = (uint)Math.Max(0, action.PhysicalDisc);
            file.Tag.TrackCount = (uint)Math.Max(0, action.PhysicalTrackTotal ?? 0);
            file.Tag.DiscCount = (uint)Math.Max(0, action.PhysicalDiscTotal ?? 0);
            file.Tag.Year = int.TryParse(action.PhysicalReleaseDate, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var year) && year > 0 ? (uint)year : 0;
            file.Tag.Performers = (action.PhysicalArtists ?? string.Empty)
                .Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            RestorePhysicalPictures(file, action.PhysicalPicturesBefore);
            file.Save();
        }
    }

    /// <summary>
    /// Restores every field the reviewed enhancement could have overwritten, using only
    /// before-images captured before the first mutation. Used when the enhancement job or
    /// the following organization stage is interrupted.
    /// </summary>
    public Task<AlbumMergeApplyResult> RollbackEnhancementAsync(
        string operationId, CancellationToken cancellationToken)
    {
        return WithMergeLockAsync(async () =>
        {
            var manifest = ReadManifest(operationId)
                ?? throw new InvalidOperationException("Merge operation not found.");
            if (!manifest.Recoverable)
            {
                throw new InvalidOperationException("This operation predates the durable recovery journal and cannot be rolled back.");
            }

            var errors = manifest.Errors.ToList();
            var actions = manifest.Moves.Concat(manifest.WinnerMetadataMoves ?? Array.Empty<ManifestMove>()).ToList();
            foreach (var action in actions)
            {
                var path = IOFile.Exists(action.NewPath) ? action.NewPath : action.OldPath;
                if (!IOFile.Exists(path))
                {
                    errors.Add($"Cannot restore {path}: no participating file is present.");
                    continue;
                }

                try
                {
                    RestorePhysicalTags(path, action);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    errors.Add($"Could not restore before-image for {path}: {ex.Message}");
                }

                foreach (var sidecar in action.SidecarPairs ?? Array.Empty<ManifestSidecar>())
                {
                    if (!IOFile.Exists(sidecar.DestinationPath) || IOFile.Exists(sidecar.SourcePath))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(sidecar.SourceHash)
                        && !string.Equals(ComputeFileHash(sidecar.DestinationPath), sidecar.SourceHash, StringComparison.Ordinal))
                    {
                        errors.Add($"Sidecar {sidecar.DestinationPath} changed after the reviewed operation; it was not restored.");
                        continue;
                    }

                    IOFile.Move(sidecar.DestinationPath, sidecar.SourcePath);
                }
            }

            var rolledBack = manifest with
            {
                Phase = PhaseRecoveryRequired,
                EnhancementJobIds = Array.Empty<string>(),
                Errors = errors
            };
            WriteManifest(rolledBack);
            return ToResult(rolledBack);
        }, cancellationToken);
    }

    private static void RestorePhysicalPictures(TagLib.File file, string picturesBefore)
    {
        var pictures = new List<PhysicalPictureBefore>();
        try
        {
            pictures = JsonSerializer.Deserialize<List<PhysicalPictureBefore>>(
                string.IsNullOrWhiteSpace(picturesBefore) ? "[]" : picturesBefore, PictureJsonOptions)
                ?? new List<PhysicalPictureBefore>();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The journaled embedded-picture before-image is unreadable.");
        }

        var restored = new List<TagLib.IPicture>();
        foreach (var picture in pictures)
        {
            if (string.IsNullOrWhiteSpace(picture.DataBase64))
            {
                continue;
            }

            var bytes = Convert.FromBase64String(picture.DataBase64);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != picture.Sha256)
            {
                throw new InvalidOperationException("A journaled embedded picture failed its hash check; recovery will not write unverified content.");
            }

            restored.Add(new TagLib.Picture(new TagLib.ByteVector(bytes))
            {
                Type = (TagLib.PictureType)picture.Type,
                MimeType = picture.Mime,
                Description = picture.Description
            });
        }

        file.Tag.Pictures = restored.ToArray();
    }

    private static string DescribeSourceEvidence(string path)
    {
        try
        {
            if (!IOFile.Exists(path))
            {
                return "missing:" + path;
            }

            var info = new FileInfo(path);
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unavailable:" + ex.Message;
        }
    }

    private static string BuildRowStateEvidence(
        AlbumLoad winner,
        AlbumLoad source,
        IReadOnlyDictionary<long, OriginalTrackState> originalState)
    {
        var builder = new StringBuilder();
        foreach (var album in new[] { winner, source })
        {
            foreach (var pair in album.EligibleFiles.OrderBy(pair => pair.Key))
            {
                originalState.TryGetValue(pair.Key, out var state);
                builder.Append(pair.Key).Append(':')
                    .Append(state?.Album ?? string.Empty).Append(':')
                    .Append(state?.AlbumArtist ?? string.Empty).Append(':')
                    .Append(state?.TrackNo).Append(':').Append(state?.Disc).Append(':')
                    .Append(state?.Version ?? string.Empty).Append(':')
                    .Append(JsonSerializer.Serialize(album.Links.GetValueOrDefault(pair.Key))).Append('\n');
            }
        }

        return builder.ToString();
    }

    private static string ResolveManifestDirectory(string connectionString)
    {
        try
        {
            var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource)
                || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
                || dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(Path.GetTempPath(), "deezspotag-album-merges");
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            return Path.Combine(string.IsNullOrWhiteSpace(directory) ? AppContext.BaseDirectory : directory, "album-merges");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return Path.Combine(Path.GetTempPath(), "deezspotag-album-merges");
        }
    }

    private string ManifestPath(string operationId)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(
                operationId, "^[a-f0-9]{32}$", System.Text.RegularExpressions.RegexOptions.None,
                TimeSpan.FromMilliseconds(250)))
        {
            throw new InvalidOperationException("Invalid merge operation id.");
        }

        return Path.Combine(_manifestDirectory, operationId + ".json");
    }

    private void WriteManifest(MergeManifest manifest)
    {
        Directory.CreateDirectory(_manifestDirectory);
        var path = ManifestPath(manifest.OperationId);
        var temporary = path + ".tmp";
        IOFile.WriteAllText(temporary, JsonSerializer.Serialize(manifest, ManifestJsonOptions));
        IOFile.Move(temporary, path, overwrite: true);
    }

    private MergeManifest? ReadManifest(string operationId)
    {
        var path = ManifestPath(operationId);
        return IOFile.Exists(path)
            ? JsonSerializer.Deserialize<MergeManifest>(IOFile.ReadAllText(path), ManifestJsonOptions)
            : null;
    }

    private static AlbumMergeApplyResult ToResult(
        MergeManifest manifest, int filesMoved, int sidecarsMoved, int tracksReassigned)
        => new(
            manifest.OperationId,
            manifest.MigrationCompleted,
            filesMoved,
            sidecarsMoved,
            tracksReassigned,
            manifest.AffectedFilePaths,
            manifest.EnhancementJobIds,
            manifest.Errors,
            manifest.EnhancementJobIds.Count > 0,
            manifest.MigrationCompleted);
}
