using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Review;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class ReviewStoreTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "review-store-" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;

    public ReviewStoreTest()
    {
        _dbPath = Path.Join(_root, "review-store", "review.db");
        Directory.CreateDirectory(_root);
    }

    private ReviewStore CreateStore() => new(_dbPath, NullLogger<ReviewStore>.Instance);

    [Fact]
    public void CandidateSource_DistinguishesFinalizedMetadataFromFingerprintAndUnknownProviders()
    {
        Assert.Equal("finalized_file", ReviewApiController.GetCandidateSource(new ReviewStore.ReviewItem
        {
            RunIntent = "watchlist_finalization_backfill",
            CandidateTitle = "MBEGU MBILI"
        }));
        Assert.Equal("shazam", ReviewApiController.GetCandidateSource(new ReviewStore.ReviewItem
        {
            RunIntent = "manual_enrichment",
            Reason = "Audio fingerprint conflicts with the file's existing identity.",
            CandidateTitle = "Coke Riddim Instrumental"
        }));
        Assert.Equal("candidate", ReviewApiController.GetCandidateSource(new ReviewStore.ReviewItem
        {
            RunIntent = "manual_enrichment",
            Reason = "Provider match rejected.",
            CandidateTitle = "Other title"
        }));
    }

    [Fact]
    public void UpsertFlagged_PersistsQueuedSnapshotDestinationAndFlaggedFields()
    {
        var store = CreateStore();
        var reviewPath = Path.Join(_root, "review", "Artist", "Album", "song.flac");
        var item = new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusPending,
            JobId = "job-1",
            RunIntent = "download_enrichment",
            Reason = "fingerprint conflict",
            OriginalPath = Path.Join(_root, "staging", "song.flac"),
            ReviewPath = reviewPath,
            DestinationFolderId = 7,
            ProfileId = "profile-7",
            ProfileName = "Profile Seven",
            SourceTitle = "Queued Title",
            SourceArtist = "Same Artist",
            SourceAlbum = "Queued Album",
            SourceIsrc = "AAA111",
            SourceDurationSeconds = 200,
            CandidateTitle = "Candidate Title",
            CandidateArtist = "Same Artist",
            CandidateAlbum = "Queued Album",
            CandidateIsrc = "BBB222",
            CandidateDurationSeconds = 200.4
        };

        var persisted = store.UpsertFlagged(item);

        Assert.Equal(new[] { "title", "isrc" }, persisted.FlaggedFields);

        var reopened = CreateStore();
        var loaded = Assert.Single(reopened.ListPending());
        Assert.Equal(persisted.Id, loaded.Id);
        Assert.Equal(7, loaded.DestinationFolderId);
        Assert.Equal("profile-7", loaded.ProfileId);
        Assert.Equal("Queued Title", loaded.SourceTitle);
        Assert.Equal("Candidate Title", loaded.CandidateTitle);
        Assert.Equal(200, loaded.SourceDurationSeconds);
    }

    [Fact]
    public void ReviewRouting_MovesFlaggedFileIntoReviewFolderAndMarksPending()
    {
        var store = CreateStore();
        var downloadRoot = Path.Join(_root, "downloads");
        var sourcePath = Path.Join(downloadRoot, "Artist", "Album", "song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, "audio");
        var reviewRoot = Path.Join(_root, "review-root");

        var routed = ReviewRouting.RouteFlaggedFile(
            store,
            new ReviewStore.ReviewItem
            {
                Reason = "Finalized audio identity does not match the monitored playlist track.",
                OriginalPath = sourcePath,
                SourceTitle = "Queued Title",
                SourceArtist = "Same Artist",
                CandidateTitle = "Candidate Title",
                CandidateArtist = "Same Artist"
            },
            reviewRoot,
            downloadRoot,
            NullLogger.Instance);

        Assert.NotNull(routed);
        Assert.False(File.Exists(sourcePath));
        Assert.True(File.Exists(routed!.ReviewPath));
        Assert.Equal(
            Path.Join(reviewRoot, "Artist", "Album", "song.flac"),
            routed.ReviewPath);
        Assert.Equal(new[] { "title" }, routed.FlaggedFields);
        Assert.Equal(ReviewStore.StatusPending, Assert.Single(store.ListPending()).Status);
    }

    [Fact]
    public void UpdateSourceSnapshot_FillsMissingSourceAndRecomputesFlaggedFields()
    {
        var store = CreateStore();
        var persisted = store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusPending,
            Reason = "Finalized audio identity does not match the monitored playlist track.",
            ReviewPath = Path.Join(_root, "review", "song.flac"),
            CandidateTitle = "Disco Inferno",
            CandidateArtist = "50 Cent",
            CandidateAlbum = "Disco Inferno",
            CandidateIsrc = "USIR10401085",
            CandidateDurationSeconds = 214.226
        });
        Assert.Empty(persisted.FlaggedFields);

        Assert.True(store.UpdateSourceSnapshot(
            persisted.Id,
            title: "Disco Inferno (feat. someone)",
            artist: "50 Cent",
            album: "Disco Inferno",
            isrc: "USIR10401085",
            durationSeconds: 200));

        var repaired = store.GetById(persisted.Id);
        Assert.NotNull(repaired);
        Assert.Equal("Disco Inferno (feat. someone)", repaired!.SourceTitle);
        Assert.Equal(new[] { "title", "duration" }, repaired.FlaggedFields);

        // Existing source values are preserved, never overwritten.
        Assert.True(store.UpdateSourceSnapshot(persisted.Id, "Other Title", null, null, null, null));
        Assert.Equal("Disco Inferno (feat. someone)", store.GetById(persisted.Id)!.SourceTitle);
    }

    [Fact]
    public void ComputeEffectiveFlaggedFields_DerivesConflictsFromCurrentTagsWhenNoCandidateWasCaptured()
    {
        // Provider-failure shape: queued snapshot exists, no candidate captured,
        // and the file was partially rewritten before the failure.
        var item = new ReviewStore.ReviewItem
        {
            SourceTitle = "Pac-Man (original full version)",
            SourceArtist = "Power-Pill",
            SourceAlbum = "Pac-Man",
            SourceIsrc = null,
            SourceDurationSeconds = 245
        };

        var current = new ReviewStore.ReviewFileTags(
            Title: "Pac-Man",
            Artist: "Power-Pill",
            Album: "Pac-Man",
            Isrc: null,
            DurationSeconds: 245.3);

        Assert.Equal(new[] { "title" }, ReviewStore.ComputeEffectiveFlaggedFields(item, current));

        // Stored candidate-based fields always win when present.
        item.FlaggedFieldsJson = "[\"artist\"]";
        Assert.Equal(new[] { "artist" }, ReviewStore.ComputeEffectiveFlaggedFields(item, current));

        // Legacy audio-only shape: source snapshot == current tags, so there is
        // genuinely no conflict data to highlight.
        var untouched = new ReviewStore.ReviewItem
        {
            SourceTitle = "Song",
            SourceArtist = "Artist",
            FlaggedFieldsJson = "[]"
        };
        var sameTags = new ReviewStore.ReviewFileTags("Song", "Artist", null, null, null);
        Assert.Empty(ReviewStore.ComputeEffectiveFlaggedFields(untouched, sameTags));
        Assert.Empty(ReviewStore.ComputeEffectiveFlaggedFields(untouched, null));
    }

    [Fact]
    public void UpsertFlagged_ReplayWithThinSnapshotPreservesOriginalSnapshotAndDestination()
    {
        var store = CreateStore();
        var reviewPath = Path.Join(_root, "review", "Artist", "Album", "song.flac");
        var first = store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusPending,
            JobId = "job-1",
            Reason = "fingerprint conflict",
            ReviewPath = reviewPath,
            DestinationFolderId = 7,
            ProfileId = "profile-7",
            ProfileName = "Profile Seven",
            SourceTitle = "Queued Title",
            SourceArtist = "Same Artist",
            SourceAlbum = "Queued Album",
            SourceIsrc = "AAA111",
            SourceDurationSeconds = 200,
            CandidateTitle = "Candidate Title",
            CandidateArtist = "Same Artist",
            CandidateAlbum = "Queued Album",
            CandidateIsrc = "BBB222",
            CandidateDurationSeconds = 200.4
        });
        var createdAt = first.CreatedAt;

        // A replayed review status typically arrives in routing state and may carry
        // none of the snapshot/destination fields captured by the first flag.
        var replayed = store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusRouting,
            JobId = "job-2",
            ReviewPath = reviewPath
        });

        Assert.Equal(first.Id, replayed.Id);
        Assert.Equal(ReviewStore.StatusPending, replayed.Status);
        Assert.Equal(createdAt, replayed.CreatedAt);
        Assert.Equal("job-2", replayed.JobId);
        Assert.Equal("fingerprint conflict", replayed.Reason);
        Assert.Equal(7, replayed.DestinationFolderId);
        Assert.Equal("profile-7", replayed.ProfileId);
        Assert.Equal("Queued Title", replayed.SourceTitle);
        Assert.Equal("Candidate Title", replayed.CandidateTitle);
        Assert.Equal("BBB222", replayed.CandidateIsrc);
        Assert.Equal(200.4, replayed.CandidateDurationSeconds);
        Assert.Equal(new[] { "title", "isrc" }, replayed.FlaggedFields);

        var reopened = CreateStore();
        var loaded = Assert.Single(reopened.ListPending());
        Assert.Equal(first.Id, loaded.Id);
        Assert.Equal("Queued Title", loaded.SourceTitle);
        Assert.Equal(7, loaded.DestinationFolderId);
    }

    [Fact]
    public void UpsertFlagged_PersistsQueuedPreviewIdentity_AndUpdateQueuedPreviewFillsOnlyMissing()
    {
        var store = CreateStore();
        var reviewPath = Path.Join(_root, "review", "song.flac");
        var persisted = store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusPending,
            ReviewPath = reviewPath,
            QueuedDeezerTrackId = "12345",
            SourceTitle = "Queued Title",
            CandidateTitle = "Candidate Title"
        });
        Assert.Equal("12345", persisted.QueuedDeezerTrackId);
        Assert.Null(persisted.QueuedPreviewUrl);

        // Fills the still-missing preview URL without overwriting the Deezer id.
        store.UpdateQueuedPreview(persisted.Id, "99999", "https://preview.example/song.mp3");
        var loaded = CreateStore().GetById(persisted.Id);
        Assert.NotNull(loaded);
        Assert.Equal("12345", loaded!.QueuedDeezerTrackId);
        Assert.Equal("https://preview.example/song.mp3", loaded.QueuedPreviewUrl);

        // A later capture never replaces values already known.
        store.UpdateQueuedPreview(persisted.Id, "77777", "https://preview.example/other.mp3");
        loaded = CreateStore().GetById(persisted.Id);
        Assert.Equal("12345", loaded!.QueuedDeezerTrackId);
        Assert.Equal("https://preview.example/song.mp3", loaded.QueuedPreviewUrl);
    }

    [Fact]
    public void LegacySchemaWithoutQueuedPreviewColumns_IsMigratedInPlace()
    {
        var legacyDir = Path.Join(_root, "legacy");
        Directory.CreateDirectory(legacyDir);
        var legacyDb = Path.Join(legacyDir, "review.db");
        var reviewPath = Path.Join(_root, "review", "legacy-song.flac");

        // Schema as created before queued-preview capture existed.
        using (var connection = new SqliteConnection($"Data Source={legacyDb}"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = """
                CREATE TABLE review_items (
                    id TEXT NOT NULL PRIMARY KEY,
                    status TEXT NOT NULL,
                    created_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL,
                    job_id TEXT,
                    run_intent TEXT,
                    reason TEXT,
                    original_path TEXT,
                    review_path TEXT NOT NULL,
                    destination_folder_id INTEGER,
                    profile_id TEXT,
                    profile_name TEXT,
                    manual_release_preference TEXT,
                    source_title TEXT,
                    source_artist TEXT,
                    source_album TEXT,
                    source_isrc TEXT,
                    source_duration_seconds REAL,
                    candidate_title TEXT,
                    candidate_artist TEXT,
                    candidate_album TEXT,
                    candidate_isrc TEXT,
                    candidate_duration_seconds REAL,
                    flagged_fields_json TEXT NOT NULL,
                    legacy_report_path TEXT,
                    return_job_id TEXT,
                    staging_path TEXT,
                    disregard_path TEXT
                );
                INSERT INTO review_items (id, status, created_utc, updated_utc, review_path, flagged_fields_json)
                VALUES ('legacy1', 'pending', '2026-01-01T00:00:00.0000000+00:00', '2026-01-01T00:00:00.0000000+00:00', @path, '[]');
                """;
            create.Parameters.AddWithValue("@path", reviewPath);
            create.ExecuteNonQuery();
        }

        var store = new ReviewStore(legacyDb, NullLogger<ReviewStore>.Instance);
        var loaded = Assert.Single(store.ListPending());
        Assert.Equal("legacy1", loaded.Id);
        Assert.Null(loaded.QueuedDeezerTrackId);
        Assert.Null(loaded.QueuedPreviewUrl);

        store.UpdateQueuedPreview("legacy1", "424242", null);
        var updated = store.GetById("legacy1");
        Assert.Equal("424242", updated!.QueuedDeezerTrackId);
    }

    [Fact]
    public void DetermineContentKind_UsesPathThenChannels()
    {
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Atmos,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(2, "2.0", "/music/Atmos/Album/song.m4a"));
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Podcast,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(2, "2.0", "/music/Podcasts/show.mp3"));
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Video,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(2, "2.0", "/music/Videos/clip.mkv"));
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Atmos,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(6, "5.1", null));
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Atmos,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(0, "7.1.4", null));
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Stereo,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(2, "2.0", null));
        Assert.Equal(
            DeezSpoTag.Services.Library.FolderContentRole.Stereo,
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(1, "1.0", null));
        Assert.Null(
            DeezSpoTag.Web.Controllers.Api.ReviewApiController.DetermineContentKind(0, null, null));
    }

    [Fact]
    public void BuildDestinationOptions_ContentMatchFirst_AndExcludesDisabledAndNonMusic()
    {
        DeezSpoTag.Services.Library.FolderDto Folder(
            long id, string name, bool enabled, string desiredQuality) =>
            new(id, $"/music/{name}", name, enabled, null, null, desiredQuality, null, true, false, null, null);

        var folders = new[]
        {
            Folder(1, "Stereo Library", true, "lossless"),
            Folder(2, "Atmos Library", true, "atmos"),
            Folder(3, "Video Library", true, "video"),
            Folder(4, "Disabled Atmos", false, "atmos")
        };

        var forAtmos = DeezSpoTag.Web.Controllers.Api.ReviewApiController.BuildDestinationOptions(
            folders, DeezSpoTag.Services.Library.FolderContentRole.Atmos);
        Assert.Equal(new long[] { 2, 1 }, forAtmos.Select(option => option.Id).ToArray());
        Assert.True(forAtmos[0].IsContentMatch);
        Assert.Equal("atmos", forAtmos[0].Role);
        Assert.False(forAtmos[1].IsContentMatch);

        var forStereo = DeezSpoTag.Web.Controllers.Api.ReviewApiController.BuildDestinationOptions(
            folders, DeezSpoTag.Services.Library.FolderContentRole.Stereo);
        Assert.Equal(new long[] { 1, 2 }, forStereo.Select(option => option.Id).ToArray());
        Assert.True(forStereo[0].IsContentMatch);

        var forUnknown = DeezSpoTag.Web.Controllers.Api.ReviewApiController.BuildDestinationOptions(folders, null);
        Assert.Equal(new long[] { 1, 2 }, forUnknown.Select(option => option.Id).ToArray());
        Assert.All(forUnknown, option => Assert.False(option.IsContentMatch));
    }

    [Fact]
    public void ImportLegacy_ImportsReportsAndBareAudioOnce_AndSkipsDeleteFolder()
    {
        var reviewRoot = Path.Join(_root, "review");
        var reported = Path.Join(reviewRoot, "Artist", "reported.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(reported)!);
        File.WriteAllText(reported, "audio-one");
        File.WriteAllText(
            Path.ChangeExtension(reported, ".review.txt"),
            """
            DeezSpoTag AutoTag Review
            Timestamp: 2026-01-02T03:04:05.0000000+00:00
            Job Id: legacy-job-9
            Reason: Shazam disagrees with the embedded identity.
            Original path: /staging/reported.flac
            Review path: /review/reported.flac

            Source
            Title: Queued Title
            Artist: Queued Artist
            ISRC: OLD123
            Duration seconds: 180

            Shazam candidate
            Title: Candidate Title
            Artist: Queued Artist
            ISRC: NEW456
            Duration seconds: 184
            """);

        var bare = Path.Join(reviewRoot, "bare.mp3");
        File.WriteAllText(bare, "audio-two");

        var discarded = Path.Join(reviewRoot, "delete", "old.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(discarded)!);
        File.WriteAllText(discarded, "audio-three");

        var store = CreateStore();
        ReviewStore.ReviewFileTags ReadTags(string path) => new(
            Path.GetFileName(path) == "bare.mp3" ? "Bare Title" : null,
            "Bare Artist",
            "Bare Album",
            "BARE001",
            150);

        Assert.Equal(2, store.ImportLegacy(reviewRoot, ReadTags));
        Assert.Equal(0, store.ImportLegacy(reviewRoot, ReadTags));

        var pending = store.ListPending();
        Assert.Equal(2, pending.Count);

        var fromReport = pending.Single(item => item.ReviewPath == reported);
        Assert.Equal("legacy-job-9", fromReport.JobId);
        Assert.Equal("Queued Title", fromReport.SourceTitle);
        Assert.Equal("Candidate Title", fromReport.CandidateTitle);
        Assert.Equal("NEW456", fromReport.CandidateIsrc);
        Assert.Equal(184, fromReport.CandidateDurationSeconds);
        Assert.Contains("title", fromReport.FlaggedFields);
        Assert.Contains("duration", fromReport.FlaggedFields);

        var fromTags = pending.Single(item => item.ReviewPath == bare);
        Assert.Equal("Bare Title", fromTags.SourceTitle);
        Assert.Null(fromTags.CandidateTitle);
        Assert.Empty(fromTags.FlaggedFields);
    }

    [Fact]
    public void ReconcileRouting_CompletesInterruptedFlag()
    {
        var store = CreateStore();
        var stale = DateTimeOffset.UtcNow.AddMinutes(-10);

        // Crash after the row insert but before the move: audio still at the original path.
        var originalPath = Path.Join(_root, "staging", "song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(originalPath)!);
        File.WriteAllText(originalPath, "still-original");
        var stranded = new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusRouting,
            CreatedAt = stale,
            UpdatedAt = stale,
            OriginalPath = originalPath,
            ReviewPath = Path.Join(_root, "review", "song.flac"),
            Reason = "interrupted"
        };
        store.UpsertFlagged(stranded);

        // Crash after the move but before the pending mark: audio already in review.
        var movedReviewPath = Path.Join(_root, "review", "moved.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(movedReviewPath)!);
        File.WriteAllText(movedReviewPath, "already-moved");
        var moved = new ReviewStore.ReviewItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Status = ReviewStore.StatusRouting,
            CreatedAt = stale,
            UpdatedAt = stale,
            OriginalPath = Path.Join(_root, "staging", "moved.flac"),
            ReviewPath = movedReviewPath,
            Reason = "interrupted"
        };
        store.UpsertFlagged(moved);

        Assert.Equal(2, store.ReconcileRouting());

        Assert.True(File.Exists(stranded.ReviewPath));
        Assert.False(File.Exists(originalPath));
        var pending = store.ListPending();
        Assert.Equal(2, pending.Count);
        Assert.All(pending, item => Assert.Equal(ReviewStore.StatusPending, item.Status));
    }

    [Fact]
    public void MoveToDisregardFolder_MovesFileWithoutDeletingIt()
    {
        var reviewRoot = Path.Join(_root, "review");
        var source = Path.Join(reviewRoot, "Artist", "Album", "song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "keep these bytes");

        var destination = ReviewFileOperations.MoveToDisregardFolder(source, reviewRoot);

        Assert.Equal(Path.Join(reviewRoot, "delete", "Artist", "Album", "song.flac"), destination);
        Assert.False(File.Exists(source));
        Assert.Equal("keep these bytes", File.ReadAllText(destination));

        // A second file with the same relative name is suffixed, never overwritten.
        File.WriteAllText(source, "second take");
        var second = ReviewFileOperations.MoveToDisregardFolder(source, reviewRoot);
        Assert.NotEqual(destination, second);
        Assert.Equal("second take", File.ReadAllText(second));
        Assert.Equal("keep these bytes", File.ReadAllText(destination));
    }

    [Fact]
    public void QuickTagReviewRoot_IsOnlyAllowedWhenSuppliedExplicitly()
    {
        var reviewRoot = Path.Join(_root, "review");
        Directory.CreateDirectory(reviewRoot);
        var audioPath = Path.Join(reviewRoot, "song.flac");
        File.WriteAllText(audioPath, "not really audio");

        var service = CreateQuickTagService();

        Assert.ThrowsAny<Exception>(() => service.OpenAudio(audioPath));

        var opened = service.OpenAudio(audioPath, [reviewRoot]);
        try
        {
            Assert.Equal(audioPath, opened.Path);
            Assert.Equal("audio/flac", opened.ContentType);
        }
        finally
        {
            opened.Stream.Dispose();
        }

        Assert.ThrowsAny<Exception>(() => service.OpenAudio(audioPath, [Path.Join(_root, "somewhere-else")]));
    }

    // 1x1 white JPEG fixture.
    private const string TinyJpegBase64 =
        "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////2wBDAf//////////////////////////////////////////////////////////////////////////////////////wAARCAAQABADAREAAhEBAxEB/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/xAAUAQEAAAAAAAAAAAAAAAAAAAAA/8QAFBEBAAAAAAAAAAAAAAAAAAAAAP/aAAwDAQACEQMRAD8AvwH/2Q==";

    [Fact]
    public void LoadThumbnail_FindsPictureStoredOnlyInNonPrimaryTag()
    {
        var dir = Path.Join(_root, "thumb-fixture");
        Directory.CreateDirectory(dir);
        var path = Path.Join(dir, "song.flac");

        // Minimal FLAC (fLaC + STREAMINFO + empty VORBIS_COMMENT) that TagLib opens.
        using (var stream = new FileStream(path, FileMode.CreateNew))
        {
            stream.Write(System.Text.Encoding.ASCII.GetBytes("fLaC"));
            stream.WriteByte(0x00);
            stream.Write(new byte[] { 0, 0, 34 });
            stream.Write(new byte[34]);
            stream.WriteByte(0x84);
            stream.Write(new byte[] { 0, 0, 8 });
            stream.Write(new byte[8]);
        }

        var jpeg = Convert.FromBase64String(TinyJpegBase64);
        using (var file = TagLib.File.Create(path))
        {
            var xiph = file.GetTag(TagLib.TagTypes.Xiph, create: true)!;
            xiph.Pictures =
            [
                new TagLib.Picture(jpeg)
                {
                    Type = TagLib.PictureType.FrontCover,
                    MimeType = "image/jpeg",
                    Filename = "cover.jpg",
                    Description = "fixture"
                }
            ];
            file.Save();
        }

        // Fixture sanity: the picture lives only in the Xiph tag, exactly like the
        // real flagged FLAC whose primary tag reported no pictures at all.
        using (var file = TagLib.File.Create(path))
        {
            Assert.Empty(file.Tag.Pictures);
            Assert.Single(file.GetTag(TagLib.TagTypes.Xiph, create: false)!.Pictures);
        }

        var service = CreateQuickTagService();
        var bytes = service.LoadThumbnail(path, 88, crop: true, [dir]);

        Assert.True(bytes.Length > 2);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xD8, bytes[1]);
    }

    [Fact]
    public void TryLoadFolderCover_FindsSiblingThenAncestorAndStaysInsideReviewRoot()
    {
        var reviewRoot = Path.Join(_root, "covers", "review");
        var albumDir = Path.Join(reviewRoot, "Artist", "Album");
        Directory.CreateDirectory(albumDir);
        var audioPath = Path.Join(albumDir, "song.flac");
        File.WriteAllText(audioPath, "not really audio");

        // No artwork anywhere yet.
        Assert.False(DeezSpoTag.Web.Controllers.Api.ReviewApiController.TryLoadFolderCover(
            audioPath, reviewRoot, 88, out var missing));
        Assert.Empty(missing);

        // A cover one directory up (Artist/folder.jpg) is found.
        File.WriteAllBytes(Path.Join(reviewRoot, "Artist", "cover.jpg"), Convert.FromBase64String(TinyJpegBase64));
        Assert.True(DeezSpoTag.Web.Controllers.Api.ReviewApiController.TryLoadFolderCover(
            audioPath, reviewRoot, 88, out var fromParent));
        Assert.Equal(0xFF, fromParent[0]);
        Assert.Equal(0xD8, fromParent[1]);

        // A sibling cover in the album folder wins over the ancestor one.
        using (var png = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(4, 4))
        using (var pngStream = new MemoryStream())
        {
            png.SaveAsPng(pngStream);
            File.WriteAllBytes(Path.Join(albumDir, "folder.png"), pngStream.ToArray());
        }
        Assert.True(DeezSpoTag.Web.Controllers.Api.ReviewApiController.TryLoadFolderCover(
            audioPath, reviewRoot, 88, out var fromSibling));
        Assert.NotEqual(fromParent, fromSibling);

        // Artwork outside the review root is never reached.
        var outsideDir = Path.Join(_root, "covers", "elsewhere");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllBytes(Path.Join(outsideDir, "cover.jpg"), Convert.FromBase64String(TinyJpegBase64));
        var bareAudio = Path.Join(reviewRoot, "bare.mp3");
        File.WriteAllText(bareAudio, "audio");
        Assert.False(DeezSpoTag.Web.Controllers.Api.ReviewApiController.TryLoadFolderCover(
            bareAudio, reviewRoot, 88, out _));
    }

    private static QuickTagService CreateQuickTagService()
    {
        var service = (QuickTagService)RuntimeHelpers.GetUninitializedObject(typeof(QuickTagService));
        typeof(QuickTagService)
            .GetField("_logger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, NullLogger<QuickTagService>.Instance);
        return service;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
