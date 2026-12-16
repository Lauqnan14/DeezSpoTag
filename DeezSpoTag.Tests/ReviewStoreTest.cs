using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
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

    private static string WriteFile(string path, string content = "content")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private ReviewStore.ReviewItem Route(
        ReviewStore store,
        string sourcePath,
        string reviewRoot,
        string sourceRoot,
        string? artist = null,
        string? album = null)
    {
        var routed = ReviewRouting.RouteFlaggedFile(
            store,
            new ReviewStore.ReviewItem
            {
                Reason = "test flag",
                OriginalPath = sourcePath,
                SourceArtist = artist,
                SourceAlbum = album
            },
            reviewRoot,
            sourceRoot,
            NullLogger.Instance);
        Assert.NotNull(routed);
        return routed!;
    }

    [Fact]
    public void ReviewRouting_OnlyAlbumOfArtist_MovesWholeArtistTreeIncludingArtwork()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var artistDir = Path.Join(library, "Artist One");
        var albumDir = Path.Join(artistDir, "Album One");
        var audio = WriteFile(Path.Join(albumDir, "Artist One - Song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "Artist One - Song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "album cover");
        WriteFile(Path.Join(artistDir, "folder.jpg"), "artist artwork");

        var routed = Route(store, audio, review, library);

        var expectedAudio = Path.Join(review, "Artist One", "Album One", "Artist One - Song.flac");
        Assert.Equal(expectedAudio, routed.ReviewPath);
        Assert.Equal(ReviewStore.StatusPending, routed.Status);
        Assert.True(File.Exists(expectedAudio));
        Assert.True(File.Exists(Path.Join(review, "Artist One", "Album One", "Artist One - Song.lrc")));
        Assert.True(File.Exists(Path.Join(review, "Artist One", "Album One", "cover.jpg")));
        Assert.True(File.Exists(Path.Join(review, "Artist One", "folder.jpg")));
        Assert.False(Directory.Exists(artistDir), "the whole artist folder moved, so nothing of it remains");
        Assert.False(string.IsNullOrWhiteSpace(store.GetById(routed.Id)!.MovePlanJson),
            "the bundle plan is persisted on the row before anything moves");
    }

    [Fact]
    public void ReviewRouting_OnlyTrackInAlbum_MovesWholeAlbumAndCopiesArtistArtwork()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var artistDir = Path.Join(library, "Artist");
        var albumDir = Path.Join(artistDir, "Album");
        var otherAlbumDir = Path.Join(artistDir, "Other Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.ttml"), "lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        WriteFile(Path.Join(albumDir, "booklet.pdf"), "booklet");
        WriteFile(Path.Join(artistDir, "folder.jpg"), "artist artwork");
        var otherAudio = WriteFile(Path.Join(otherAlbumDir, "other.flac"), "other audio");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "song.flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.ttml")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "cover.jpg")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "booklet.pdf")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "folder.jpg")), "artist artwork is copied into Review");
        Assert.True(File.Exists(Path.Join(artistDir, "folder.jpg")), "the original artist artwork stays with the other releases");
        Assert.True(File.Exists(otherAudio), "unrelated releases are never touched");
        Assert.False(Directory.Exists(albumDir));
    }

    [Fact]
    public void ReviewRouting_SharedAlbum_MovesOnlyFlaggedAudioAndSidecarsAndCopiesArtwork()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var artistDir = Path.Join(library, "Artist");
        var albumDir = Path.Join(artistDir, "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        var otherAudio = WriteFile(Path.Join(albumDir, "other.flac"), "other audio");
        WriteFile(Path.Join(albumDir, "other.lrc"), "other lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        WriteFile(Path.Join(artistDir, "folder.jpg"), "artist artwork");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "song.flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "cover.jpg")), "album cover is copied for Review");
        Assert.True(File.Exists(Path.Join(review, "Artist", "folder.jpg")), "artist artwork is copied for Review");
        Assert.False(File.Exists(audio));
        Assert.False(File.Exists(Path.Join(albumDir, "song.lrc")));
        Assert.True(File.Exists(otherAudio), "the unflagged track stays");
        Assert.True(File.Exists(Path.Join(albumDir, "other.lrc")));
        Assert.True(File.Exists(Path.Join(albumDir, "cover.jpg")), "the original cover stays with the remaining tracks");
        Assert.True(File.Exists(Path.Join(artistDir, "folder.jpg")));
    }

    [Fact]
    public void ReviewRouting_DiscSubfolder_PreservesDiscStructureAndCopiesDiscArtwork()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var discDir = Path.Join(albumDir, "Disc 2");
        var audio = WriteFile(Path.Join(discDir, "song.flac"), "audio");
        WriteFile(Path.Join(discDir, "cover.jpg"), "disc cover");
        WriteFile(Path.Join(albumDir, "Disc 1", "other.flac"), "other audio");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "album cover");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "Disc 2", "song.flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "Disc 2", "cover.jpg")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "cover.jpg")));
        Assert.False(File.Exists(audio));
        Assert.True(File.Exists(Path.Join(discDir, "cover.jpg")), "disc artwork original stays (only a copy travelled)");
        Assert.True(File.Exists(Path.Join(albumDir, "Disc 1", "other.flac")));
    }

    [Fact]
    public void ReviewRouting_CollisionSuffixesAudioAndSidecarsTogetherWithoutOverwriting()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "new audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "new lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");
        var existingAudio = WriteFile(Path.Join(review, "Artist", "Album", "song.flac"), "existing audio");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "song (1).flac"), routed.ReviewPath);
        Assert.Equal(ReviewStore.StatusPending, routed.Status);
        Assert.True(
            string.Equals("existing audio", File.ReadAllText(existingAudio), StringComparison.Ordinal),
            "an unrelated file in Review is never overwritten");
        Assert.Equal("new audio", File.ReadAllText(routed.ReviewPath));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song (1).lrc")),
            "the sidecar follows the audio's collision suffix");
    }

    [Fact]
    public void ReviewRouting_UnrelatedArtistFile_BlocksWholeArtistMoveButAlbumStillMoves()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var artistDir = Path.Join(library, "Artist");
        var albumDir = Path.Join(artistDir, "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        WriteFile(Path.Join(artistDir, "folder.jpg"), "artist artwork");
        var notes = WriteFile(Path.Join(artistDir, "notes.txt"), "unrelated");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "song.flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "cover.jpg")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "folder.jpg")), "artist artwork is copied, not moved, when unrelated files remain");
        Assert.True(File.Exists(notes), "unrelated files in the artist folder are left intact");
        Assert.True(File.Exists(Path.Join(artistDir, "folder.jpg")));
        Assert.False(Directory.Exists(albumDir));
    }

    [Fact]
    public void ReviewRouting_FlatSource_UsesQueuedArtistAndAlbumMetadata()
    {
        var store = CreateStore();
        var downloads = Path.Join(_root, "downloads");
        var review = Path.Join(_root, "review");
        var audio = WriteFile(Path.Join(downloads, "song.flac"), "audio");
        WriteFile(Path.Join(downloads, "song.lrc"), "lyrics");
        var unrelated = WriteFile(Path.Join(downloads, "unrelated.txt"), "stay");

        var routed = Route(store, audio, review, downloads, artist: "Flat Artist", album: "Flat Album");

        Assert.Equal(Path.Join(review, "Flat Artist", "Flat Album", "song.flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Flat Artist", "Flat Album", "song.lrc")));
        Assert.True(File.Exists(unrelated), "flat download folders are never emptied wholesale");
    }

    [Fact]
    public void ReconcileRouting_CompletesRecordedPlanAfterCrashBetweenAudioAndSidecar()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        var otherAudio = WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        item.ReviewPath = audioOperation.DestinationPath;
        item.MovePlanJson = ReviewRouting.SerializeMovePlan(plan);
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // Simulate a crash after the audio moved but before its sidecar did:
        // our own publish left the destination and the plan's marker behind.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.Move(audio, audioOperation.DestinationPath);
        File.WriteAllText(audioOperation.PublicationMarkerPath, "");

        Assert.True(store.ReconcileRouting() >= 1);
        Assert.False(File.Exists(sidecar));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")));
        Assert.True(File.Exists(otherAudio), "unflagged tracks are untouched by recovery");
        Assert.Equal(ReviewStore.StatusPending, store.GetById(persisted.Id)!.Status);
    }

    [Fact]
    public void ReviewStore_MigratesOlderDatabaseWithoutMovePlanColumn()
    {
        var dbPath = Path.Join(_root, "legacy", "review.db");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        using (var connection = new SqliteConnection($"Data Source={dbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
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
                    queued_deezer_track_id TEXT,
                    queued_preview_url TEXT,
                    flagged_fields_json TEXT NOT NULL,
                    legacy_report_path TEXT,
                    return_job_id TEXT,
                    staging_path TEXT,
                    disregard_path TEXT
                );
                INSERT INTO review_items (id, status, created_utc, updated_utc, review_path, flagged_fields_json)
                VALUES ('legacy-1', 'pending', '2026-01-01T00:00:00.0000000+00:00', '2026-01-01T00:00:00.0000000+00:00', @path, '[]');
                """;
            command.Parameters.AddWithValue("@path", Path.Join(_root, "legacy-review", "song.flac"));
            command.ExecuteNonQuery();
        }

        var store = new ReviewStore(dbPath, NullLogger<ReviewStore>.Instance);
        var loaded = Assert.Single(store.ListPending());
        Assert.Equal("legacy-1", loaded.Id);
        Assert.Null(loaded.MovePlanJson);
    }

    [Fact]
    public void TrackSidecars_MatchSameStemOnlyAndFollowDestinationStem()
    {
        var albumDir = Path.Join(_root, "sidecars", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "song.ttml"), "ttml");
        WriteFile(Path.Join(albumDir, "song.flac.cue"), "cue");
        WriteFile(Path.Join(albumDir, "other.lrc"), "other lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        WriteFile(Path.Join(albumDir, "song.review.txt"), "legacy report");

        var sidecars = ReviewFileOperations.EnumerateTrackSidecars(audio)
            .Select(Path.GetFileName)
            .ToArray();
        Assert.Equal(["song.flac.cue", "song.lrc", "song.ttml"], sidecars);
        Assert.False(ReviewFileOperations.IsTrackSidecar(Path.Join(albumDir, "cover.jpg"), audio));
        Assert.False(ReviewFileOperations.IsTrackSidecar(Path.Join(albumDir, "song.review.txt"), audio));

        var destination = Path.Join(_root, "sidecar-dest", "song (1).flac");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var moved = ReviewFileOperations.MoveTrackSidecars(audio, destination);

        Assert.Equal(3, moved.Count);
        Assert.True(File.Exists(Path.Join(_root, "sidecar-dest", "song (1).lrc")));
        Assert.True(File.Exists(Path.Join(_root, "sidecar-dest", "song (1).ttml")));
        Assert.True(File.Exists(Path.Join(_root, "sidecar-dest", "song (1).cue")),
            "a compound sidecar name follows the destination audio stem");
        Assert.True(File.Exists(Path.Join(albumDir, "cover.jpg")), "shared artwork is not a track sidecar");
        Assert.True(File.Exists(Path.Join(albumDir, "other.lrc")));
    }

    [Fact]
    public void ReviewRouting_UnknownRootLayout_FallsBackToAudioAndSidecarsOnly()
    {
        var store = CreateStore();
        var review = Path.Join(_root, "review");
        var lib = Path.Join(_root, "untracked-library");
        var artistDir = Path.Join(lib, "Artist");
        var albumDir = Path.Join(artistDir, "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        var albumNotes = WriteFile(Path.Join(albumDir, "notes.txt"), "album notes");
        var artistNotes = WriteFile(Path.Join(artistDir, "notes.txt"), "artist notes");

        // No known root contains the file, so the hierarchy is only inferred:
        // nothing may move wholesale and unrelated files stay put.
        var routed = Route(store, audio, review, Path.Join(_root, "elsewhere"));

        Assert.Equal(Path.Join(review, "Artist", "Album", "song.flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "cover.jpg")));
        Assert.True(File.Exists(albumNotes));
        Assert.True(File.Exists(artistNotes));
        Assert.True(Directory.Exists(albumDir), "an inferred hierarchy never removes the album folder wholesale");
    }

    [Fact]
    public void ReviewRouting_LinkedSubtree_BlocksWholeArtistMove()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var artistDir = Path.Join(library, "Artist");
        var albumDir = Path.Join(artistDir, "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        WriteFile(Path.Join(artistDir, "folder.jpg"), "artist artwork");
        var linkedTarget = WriteFile(Path.Join(_root, "elsewhere", "linked.flac"), "linked audio");
        var linkDir = Path.Join(artistDir, "Linked");
        Directory.CreateSymbolicLink(linkDir, Path.GetDirectoryName(linkedTarget)!);

        var routed = Route(store, audio, review, library);

        // The linked subtree makes the artist tree's ownership unknowable, so
        // the whole-artist move is refused. The album itself is fully known
        // and still moves, with artist artwork copied instead of moved.
        Assert.Equal(Path.Join(review, "Artist", "Album", "song.flac"), routed.ReviewPath);
        Assert.False(Directory.Exists(albumDir));
        Assert.True(File.Exists(Path.Join(review, "Artist", "folder.jpg")));
        Assert.True(File.Exists(Path.Join(artistDir, "folder.jpg")));
        Assert.True(Directory.Exists(linkDir), "linked directories are never followed or moved");
        Assert.True(File.Exists(linkedTarget));
    }

    [Fact]
    public void ReviewRouting_ExistingSidecarCollides_WholeGroupGetsSuffix()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "new audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "new lyrics");
        var foreignSidecar = WriteFile(Path.Join(review, "Artist", "Album", "song.lrc"), "foreign lyrics");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "song (1).flac"), routed.ReviewPath);
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song (1).lrc")),
            "the sidecar takes the same suffix as its audio");
        Assert.Equal("foreign lyrics", File.ReadAllText(foreignSidecar));
    }

    [Fact]
    public void ReviewRouting_RespectsReservationsFromOtherInFlightRows()
    {
        var store = CreateStore();
        var review = Path.Join(_root, "review");
        var downloadsA = Path.Join(_root, "downloads-a");
        var downloadsB = Path.Join(_root, "downloads-b");
        var sourceA = WriteFile(Path.Join(downloadsA, "song.flac"), "audio A");
        WriteFile(Path.Join(downloadsA, "song.lrc"), "lyrics A");
        var sourceB = WriteFile(Path.Join(downloadsB, "song.flac"), "audio B");
        WriteFile(Path.Join(downloadsB, "song.lrc"), "lyrics B");

        // Row B is an unexecuted in-flight routing row: its plan reserves the
        // destinations another flag with the same metadata wants.
        var itemB = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = sourceB,
            SourceArtist = "Same Artist",
            SourceAlbum = "Same Album"
        };
        var planB = ReviewRouting.BuildMovePlan(itemB, sourceB, review, downloadsB);
        itemB.ReviewPath = planB.Operations.Single(operation => operation.Kind == "audio").DestinationPath;
        itemB.MovePlanJson = ReviewRouting.SerializeMovePlan(planB);
        itemB.Status = ReviewStore.StatusRouting;
        var reservedB = store.TrySaveReviewRoute(itemB, planB);
        Assert.True(reservedB.Reserved);

        var itemA = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = sourceA,
            SourceArtist = "Same Artist",
            SourceAlbum = "Same Album"
        };
        var planA = ReviewRouting.BuildMovePlan(
            itemA,
            sourceA,
            review,
            downloadsA,
            inFlightReserved: ToReservedSet(store.GetRoutingReservedDestinations(sourceA)));

        Assert.Equal(
            Path.Join(review, "Same Artist", "Same Album", "song (1).flac"),
            planA.Operations.Single(operation => operation.Kind == "audio").DestinationPath);
        Assert.Equal(
            Path.Join(review, "Same Artist", "Same Album", "song (1).lrc"),
            planA.Operations.Single(operation => operation.Kind == "sidecar").DestinationPath);

        // A row must never reserve against itself, or a replayed flag would
        // suffix its own destinations.
        var selfPlan = ReviewRouting.BuildMovePlan(
            itemB,
            sourceB,
            review,
            downloadsB,
            inFlightReserved: ToReservedSet(store.GetRoutingReservedDestinations(sourceB)));
        Assert.Equal(
            itemB.ReviewPath,
            selfPlan.Operations.Single(operation => operation.Kind == "audio").DestinationPath);
    }

    private static IReadOnlySet<string> ToReservedSet(IReadOnlyList<string> destinations)
        => new HashSet<string>(destinations, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ReconcileRouting_RejectsForeignDestinationAfterCrash()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        item.ReviewPath = audioOperation.DestinationPath;
        item.MovePlanJson = ReviewRouting.SerializeMovePlan(plan);
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // Crash simulation: the audio vanished and an unrelated file with
        // different content now sits at the recorded destination.
        File.Move(audio, Path.Join(_root, "vanished-audio.flac"));
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.WriteAllText(audioOperation.DestinationPath, "unrelated content with a different length");

        Assert.Equal(0, store.ReconcileRouting());
        Assert.Equal(ReviewStore.StatusRouting, store.GetById(persisted.Id)!.Status);
        Assert.Equal(
            "unrelated content with a different length",
            File.ReadAllText(audioOperation.DestinationPath));
        Assert.True(File.Exists(sidecar), "later operations are not attempted after a failed one");
    }

    [Fact]
    public void ReconcileRouting_LegacyPlanWithoutIdentity_SourceGoneStaysUnresolved()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        item.MovePlanJson = SerializePlanWithoutIdentity(item, audio, review, library, out var audioDestinationPath);
        item.ReviewPath = audioDestinationPath;
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // Legacy plan with no recorded identity and the source gone: the
        // destination cannot be verified, so the row stays unresolved.
        Directory.CreateDirectory(Path.GetDirectoryName(audioDestinationPath)!);
        File.Move(audio, audioDestinationPath);

        Assert.Equal(0, store.ReconcileRouting());
        Assert.Equal(ReviewStore.StatusRouting, store.GetById(persisted.Id)!.Status);
        Assert.True(File.Exists(sidecar), "later operations are not attempted after an unresolved one");
    }

    [Fact]
    public void ReconcileRouting_LegacyPlanWithoutIdentity_WithSourcePresentCompletes()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        item.MovePlanJson = SerializePlanWithoutIdentity(item, audio, review, library, out var audioDestinationPath);
        item.ReviewPath = audioDestinationPath;
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        Assert.True(store.ReconcileRouting() >= 1);
        Assert.Equal(ReviewStore.StatusPending, store.GetById(persisted.Id)!.Status);
        Assert.True(File.Exists(audioDestinationPath));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")));
        Assert.False(File.Exists(audio));
    }

    [Fact]
    public void ReconcileRouting_LegacyPlanWithForeignSidecarDestination_StaysUnresolved()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        item.MovePlanJson = SerializePlanWithoutIdentity(item, audio, review, library, out var audioDestinationPath);
        item.ReviewPath = audioDestinationPath;
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // The audio is at its recorded destination, but the sidecar vanished
        // and an unrelated file sits at the sidecar's destination: no identity
        // was recorded, so the sidecar operation is unresolved and the row
        // stays in routing state.
        Directory.CreateDirectory(Path.GetDirectoryName(audioDestinationPath)!);
        File.Move(audio, audioDestinationPath);
        File.Move(sidecar, Path.Join(_root, "vanished-sidecar.lrc"));
        var sidecarDestination = Path.Join(review, "Artist", "Album", "song.lrc");
        Directory.CreateDirectory(Path.GetDirectoryName(sidecarDestination)!);
        File.WriteAllText(sidecarDestination, "foreign sidecar");

        Assert.Equal(0, store.ReconcileRouting());
        Assert.Equal(ReviewStore.StatusRouting, store.GetById(persisted.Id)!.Status);
        Assert.Equal("foreign sidecar", File.ReadAllText(sidecarDestination));
    }

    private string SerializePlanWithoutIdentity(
        ReviewStore.ReviewItem item,
        string sourcePath,
        string review,
        string library,
        out string audioDestinationPath)
    {
        var plan = ReviewRouting.BuildMovePlan(item, sourcePath, review, library);
        audioDestinationPath = plan.Operations.Single(operation => operation.Kind == "audio").DestinationPath;
        var node = System.Text.Json.Nodes.JsonNode.Parse(ReviewRouting.SerializeMovePlan(plan))!.AsObject();
        foreach (var operationNode in node["Operations"]!.AsArray())
        {
            operationNode!.AsObject().Remove("ExpectedLengthBytes");
            operationNode.AsObject().Remove("ExpectedLastModifiedUtc");
            operationNode.AsObject().Remove("ContentSha256");
            operationNode.AsObject().Remove("TemporaryPath");
        }

        return node.ToJsonString();
    }

    [Fact]
    public void ExecuteMovePlan_DestinationTakenAfterPlanning_RestoresSourceAndReports()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");

        // The destination is taken between planning and execution.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.WriteAllText(audioOperation.DestinationPath, "foreign");

        Assert.False(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal("foreign", File.ReadAllText(audioOperation.DestinationPath));
        Assert.Equal("audio", File.ReadAllText(audio));
        Assert.False(Directory.GetFiles(review, "*", SearchOption.AllDirectories)
            .Any(path => path.EndsWith(".deezspotag-review-partial", StringComparison.Ordinal)),
            "no partial transfer artifact is left behind");
    }

    [Fact]
    public void ExecuteMovePlan_SourceMutatedAfterPlanning_VerifyFailsAndRestores()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");

        // The source changes after the identity was recorded: the staged
        // transfer must fail verification and be restored to the source path.
        File.WriteAllText(audio, "mutated audio");

        Assert.False(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.False(File.Exists(audioOperation.DestinationPath));
        Assert.Equal("mutated audio", File.ReadAllText(audio));
        Assert.False(Directory.GetFiles(review, "*", SearchOption.AllDirectories)
            .Any(path => path.EndsWith(".deezspotag-review-partial", StringComparison.Ordinal)));
    }

    [Fact]
    public void ExecuteMovePlan_CopyDestinationMismatch_IsReportedNotAccepted()
    {
        var coverSource = WriteFile(Path.Join(_root, "src", "cover.jpg"), "cover-bytes");
        var coverDest = Path.Join(_root, "dst", "cover.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(coverDest)!);
        File.WriteAllText(coverDest, "foreign");

        var sourceInfo = new FileInfo(coverSource);
        var plan = new ReviewRouting.ReviewMovePlan
        {
            Operations =
            [
                new ReviewRouting.ReviewFileOperation
                {
                    SourcePath = coverSource,
                    DestinationPath = coverDest,
                    Operation = "copy",
                    Kind = "album-artwork",
                    ExpectedLengthBytes = sourceInfo.Length,
                    ExpectedLastModifiedUtc = sourceInfo.LastWriteTimeUtc
                }
            ]
        };

        Assert.False(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal("foreign", File.ReadAllText(coverDest));
        Assert.True(File.Exists(coverSource), "the copy source is never consumed");
    }

    [Fact]
    public void TrackSidecars_SharedStem_StemSidecarAmbiguousButFullNameSidecarOwned()
    {
        var albumDir = Path.Join(_root, "shared-stem", "Album");
        var flac = WriteFile(Path.Join(albumDir, "song.flac"), "flac audio");
        WriteFile(Path.Join(albumDir, "song.mp3"), "mp3 audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "shared lyrics");
        WriteFile(Path.Join(albumDir, "song.flac.lrc"), "flac lyrics");
        var linkedTarget = WriteFile(Path.Join(_root, "elsewhere", "linked.ttml"), "linked lyrics");
        Directory.CreateDirectory(albumDir);
        File.CreateSymbolicLink(Path.Join(albumDir, "song.flac.ttml"), linkedTarget);

        var sidecars = ReviewFileOperations.EnumerateTrackSidecars(flac)
            .Select(Path.GetFileName)
            .ToArray();

        Assert.Equal(["song.flac.lrc"], sidecars);
        Assert.False(ReviewFileOperations.IsTrackSidecar(Path.Join(albumDir, "song.lrc"), flac),
            "a stem-only sidecar shared by two audio files stays put");
        Assert.False(ReviewFileOperations.IsTrackSidecar(Path.Join(albumDir, "song.flac.ttml"), flac),
            "linked sidecars are never claimed as owned");
    }

    [Fact]
    public void ReviewRouting_SharedStemSidecar_LeavesAmbiguousLyricsWithOtherAudio()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "flac audio");
        var otherAudio = WriteFile(Path.Join(albumDir, "song.mp3"), "mp3 audio");
        var sharedLyrics = WriteFile(Path.Join(albumDir, "song.lrc"), "shared lyrics");
        WriteFile(Path.Join(albumDir, "cover.jpg"), "cover");

        var routed = Route(store, audio, review, library);

        Assert.Equal(Path.Join(review, "Artist", "Album", "song.flac"), routed.ReviewPath);
        Assert.False(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")),
            "the ambiguous stem-only sidecar must not follow the FLAC");
        Assert.True(File.Exists(sharedLyrics));
        Assert.True(File.Exists(otherAudio));
    }

    [Fact]
    public async Task ReviewRouting_ConcurrentFlagsReserveDistinctGroupedDestinations()
    {
        var firstStore = CreateStore();
        var secondStore = CreateStore();
        _ = firstStore.ListPending();
        _ = secondStore.ListPending();
        var review = Path.Join(_root, "review");
        var downloadsA = Path.Join(_root, "downloads-a");
        var downloadsB = Path.Join(_root, "downloads-b");
        var sourceA = WriteFile(Path.Join(downloadsA, "song.flac"), "audio A");
        WriteFile(Path.Join(downloadsA, "song.lrc"), "lyrics A");
        var sourceB = WriteFile(Path.Join(downloadsB, "song.flac"), "audio B");
        WriteFile(Path.Join(downloadsB, "song.lrc"), "lyrics B");
        var foreign = WriteFile(Path.Join(review, "Same Artist", "Same Album", "song.flac"), "foreign preexisting");

        ReviewStore.ReviewItem MakeItem(string source) => new()
        {
            Reason = "test flag",
            OriginalPath = source,
            SourceArtist = "Same Artist",
            SourceAlbum = "Same Album"
        };

        // Both flags are released together so they genuinely race through
        // planning and reservation; the loser must re-plan its whole group
        // under a shared suffix (asserted below via paired contents).
        using var gate = new ManualResetEventSlim(false);
        var taskA = Task.Run(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(60));
            return ReviewRouting.RouteFlaggedFile(
                firstStore, MakeItem(sourceA), review, downloadsA, NullLogger.Instance);
        });
        var taskB = Task.Run(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(60));
            return ReviewRouting.RouteFlaggedFile(
                secondStore, MakeItem(sourceB), review, downloadsB, NullLogger.Instance);
        });
        gate.Set();
        var routedA = await taskA;
        var routedB = await taskB;

        Assert.NotNull(routedA);
        Assert.NotNull(routedB);
        Assert.Equal(ReviewStore.StatusPending, routedA!.Status);
        Assert.Equal(ReviewStore.StatusPending, routedB!.Status);
        Assert.NotEqual(routedA.ReviewPath, routedB.ReviewPath);
        Assert.Equal("foreign preexisting", File.ReadAllText(foreign));

        // Each audio arrived paired with its own sidecar, under matching stems.
        foreach (var routed in new[] { routedA, routedB })
        {
            Assert.True(File.Exists(routed.ReviewPath));
            var sidecarDestination = Path.ChangeExtension(routed.ReviewPath, ".lrc");
            Assert.True(File.Exists(sidecarDestination), $"missing sidecar {sidecarDestination}");
            var audioContent = File.ReadAllText(routed.ReviewPath);
            var sidecarContent = File.ReadAllText(sidecarDestination);
            Assert.True(
                (audioContent == "audio A" && sidecarContent == "lyrics A")
                || (audioContent == "audio B" && sidecarContent == "lyrics B"),
                "audio and sidecar contents must belong to the same track");
        }
    }

    [Fact]
    public void ReconcileRouting_ContinuesFromRecordedTemporaryFile()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        item.ReviewPath = audioOperation.DestinationPath;
        item.MovePlanJson = ReviewRouting.SerializeMovePlan(plan);
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // Crash after staging the audio to the recorded temporary path, before
        // publication and before the source was removed.
        Assert.False(string.IsNullOrWhiteSpace(audioOperation.TemporaryPath));
        var tempDir = Path.GetDirectoryName(audioOperation.TemporaryPath)!;
        Directory.CreateDirectory(tempDir);
        File.Copy(audio, audioOperation.TemporaryPath);

        Assert.True(store.ReconcileRouting() >= 1);
        Assert.Equal(ReviewStore.StatusPending, store.GetById(persisted.Id)!.Status);
        Assert.True(File.Exists(audioOperation.DestinationPath));
        Assert.False(File.Exists(audio));
        Assert.False(File.Exists(audioOperation.TemporaryPath));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")));
    }

    [Fact]
    public void ReconcileRouting_RemovesSourceAfterPublishedDestinationVerifies()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        item.ReviewPath = audioOperation.DestinationPath;
        item.MovePlanJson = ReviewRouting.SerializeMovePlan(plan);
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // Crash after the destination published (marker left behind), before
        // the source was removed.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.Copy(audio, audioOperation.DestinationPath);
        File.WriteAllText(audioOperation.PublicationMarkerPath, "");
        Assert.True(File.Exists(audio));

        Assert.True(store.ReconcileRouting() >= 1);
        Assert.Equal(ReviewStore.StatusPending, store.GetById(persisted.Id)!.Status);
        Assert.True(File.Exists(audioOperation.DestinationPath));
        Assert.False(File.Exists(audio), "the verified duplicate source is removed to finish the move");
    }

    [Fact]
    public void ReconcileRouting_RejectsForeignFileWithSameSizeAndTimestamp()
    {
        var store = CreateStore();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");
        var recordedModified = File.GetLastWriteTimeUtc(audio);

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        item.ReviewPath = audioOperation.DestinationPath;
        item.MovePlanJson = ReviewRouting.SerializeMovePlan(plan);
        item.Status = ReviewStore.StatusRouting;
        item.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var persisted = store.UpsertFlagged(item);

        // A foreign file with identical length and timestamp sits at the
        // destination, and the source is gone: the content digest differs.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.WriteAllText(audioOperation.DestinationPath, "xxxxx");
        File.SetLastWriteTimeUtc(audioOperation.DestinationPath, recordedModified);
        File.Delete(audio);

        Assert.Equal(0, store.ReconcileRouting());
        Assert.Equal(ReviewStore.StatusRouting, store.GetById(persisted.Id)!.Status);
        Assert.Equal("xxxxx", File.ReadAllText(audioOperation.DestinationPath));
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

    [Fact]
    public void TrySaveReviewRoute_ConcurrentClaims_OnlyOneDestinationOwner()
    {
        var storeA = CreateStore();
        var storeB = CreateStore();
        _ = storeA.ListPending();
        _ = storeB.ListPending();

        var destination = Path.Join(_root, "review", "Artist", "Album", "song.flac");
        ReviewStore.ReviewItem MakeItem(string id, string source) => new()
        {
            Id = id,
            Status = ReviewStore.StatusRouting,
            Reason = "test flag",
            OriginalPath = source,
            ReviewPath = destination
        };
        ReviewRouting.ReviewMovePlan MakePlan(string source) => new()
        {
            Operations =
            [
                new ReviewRouting.ReviewFileOperation
                {
                    SourcePath = source,
                    DestinationPath = destination,
                    TemporaryPath = destination + ".tmp",
                    RetirementPath = source + ".retiring",
                    Operation = "move",
                    Kind = "audio"
                }
            ]
        };

        using var barrier = new Barrier(2);
        ReviewStore.ReviewRouteReservationResult Attempt(ReviewStore store, string id, string source)
        {
            barrier.SignalAndWait(TimeSpan.FromSeconds(60));
            return store.TrySaveReviewRoute(MakeItem(id, source), MakePlan(source));
        }

        var attemptA = Task.Run(() => Attempt(storeA, "item-a", Path.Join(_root, "a", "song.flac")));
        var attemptB = Task.Run(() => Attempt(storeB, "item-b", Path.Join(_root, "b", "song.flac")));
        var results = Task.WhenAll(attemptA, attemptB).GetAwaiter().GetResult();

        Assert.Equal(1, results.Count(result => result.Reserved));
        var loser = Assert.Single(results, result => !result.Reserved);
        Assert.Contains(destination, loser.Conflicts);
        Assert.Equal(
            [destination],
            storeA.GetRoutingReservedDestinations(Path.Join(_root, "nowhere", "song.flac")));
    }

    [Fact]
    public void ReviewStore_MigratesCompositeReservationKeyToDestinationUnique()
    {
        var legacyDb = Path.Join(_root, "legacy-claims", "review.db");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyDb)!);
        var initial = new ReviewStore(legacyDb, NullLogger<ReviewStore>.Instance);
        _ = initial.ListPending();

        using (var connection = new SqliteConnection($"Data Source={legacyDb}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE review_move_reservations;
                CREATE TABLE review_move_reservations (
                    destination_path TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    PRIMARY KEY (destination_path, item_id)
                );
                INSERT INTO review_move_reservations (destination_path, item_id) VALUES
                    ('/x/song.flac', 'item-a'),
                    ('/x/song.flac', 'item-b'),
                    ('/x/other.flac', 'item-a');
                """;
            command.ExecuteNonQuery();
        }

        var migrated = new ReviewStore(legacyDb, NullLogger<ReviewStore>.Instance);
        _ = migrated.ListPending();

        using var verify = new SqliteConnection($"Data Source={legacyDb}");
        verify.Open();
        using var pragma = verify.CreateCommand();
        pragma.CommandText = "PRAGMA table_info(review_move_reservations);";
        var primaryKeyColumns = 0;
        using (var reader = pragma.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetInt32(5) > 0)
                {
                    primaryKeyColumns++;
                }
            }
        }

        Assert.Equal(1, primaryKeyColumns);

        using var count = verify.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM review_move_reservations WHERE destination_path = '/x/song.flac';";
        Assert.Equal(1L, Convert.ToInt64(count.ExecuteScalar()));
    }

    [Fact]
    public void ExecuteMovePlan_ForeignTemporaryFile_IsLeftUntouched()
    {
        var store = CreateStore();
        _ = store;
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.TemporaryPath)!);
        File.WriteAllText(audioOperation.TemporaryPath, "foreign temp");

        Assert.False(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal("foreign temp", File.ReadAllText(audioOperation.TemporaryPath));
        Assert.Equal("audio", File.ReadAllText(audio));
        Assert.False(File.Exists(audioOperation.DestinationPath));
    }

    [Fact]
    public void ExecuteMovePlan_ReplacementSourceAfterPublish_IsNotDeleted()
    {
        var store = CreateStore();
        _ = store;
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");

        // Publish the planned destination, then replace the source entry.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.Copy(audio, audioOperation.DestinationPath);
        File.WriteAllText(audio, "replacement audio");

        Assert.False(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal("audio", File.ReadAllText(audioOperation.DestinationPath));
        Assert.Equal("replacement audio", File.ReadAllText(audio));
        Assert.True(File.Exists(sidecar), "the plan stops at the failed audio operation");
    }

    [Fact]
    public void TryRollbackPlan_ReplacementSource_PreservesVerifiedOriginalAtRetirementPath()
    {
        var albumDir = Path.Join(_root, "library", "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        var stagingDir = Path.Join(_root, "staging-group");

        var plan = ReviewRouting.BuildTrackRelocationPlan(audio, stagingDir);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        Assert.True(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));

        File.WriteAllText(audio, "replacement audio");

        Assert.False(ReviewRouting.TryRollbackPlan(plan, NullLogger.Instance));
        Assert.Equal("replacement audio", File.ReadAllText(audio));
        Assert.Equal("audio", File.ReadAllText(audioOperation.RetirementPath));
        Assert.False(File.Exists(audioOperation.DestinationPath));
        Assert.True(File.Exists(sidecar), "the sidecar rolls back normally");

        File.Delete(audio);
        Assert.True(ReviewRouting.TryRollbackPlan(plan, NullLogger.Instance));
        Assert.Equal("audio", File.ReadAllText(audio));
    }

    [Fact]
    public void JobPersistenceSnapshot_IncludesResumeConfigAndDestination()
    {
        var source = new AutoTagJob
        {
            Id = "job-1",
            ResumeConfigJson = "{\"targetFiles\":[]}",
            DestinationFolderId = 42,
            ManualReleasePreference = "album"
        };
        var method = typeof(AutoTagService).GetMethod(
            "CreateCompactTerminalJob",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        var snapshot = (AutoTagJob)method.Invoke(null, [source])!;

        Assert.Equal(source.ResumeConfigJson, snapshot.ResumeConfigJson);
        Assert.Equal(42, snapshot.DestinationFolderId);
        Assert.Equal("album", snapshot.ManualReleasePreference);
    }

    [Fact]
    public async Task ReviewRouting_ConcurrentFlagsForSameSource_CreateSingleRowAndBundle()
    {
        var firstStore = CreateStore();
        var secondStore = CreateStore();
        _ = firstStore.ListPending();
        _ = secondStore.ListPending();
        var review = Path.Join(_root, "review");
        var downloads = Path.Join(_root, "downloads");
        var source = WriteFile(Path.Join(downloads, "song.flac"), "audio");
        WriteFile(Path.Join(downloads, "song.lrc"), "lyrics");
        WriteFile(Path.Join(downloads, "other.flac"), "other audio");

        ReviewStore.ReviewItem MakeItem() => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Reason = "test flag",
            OriginalPath = source,
            SourceArtist = "Same Artist",
            SourceAlbum = "Same Album"
        };

        using var gate = new ManualResetEventSlim(false);
        var taskA = Task.Run(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(60));
            return ReviewRouting.RouteFlaggedFile(
                firstStore, MakeItem(), review, downloads, NullLogger.Instance);
        });
        var taskB = Task.Run(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(60));
            return ReviewRouting.RouteFlaggedFile(
                secondStore, MakeItem(), review, downloads, NullLogger.Instance);
        });
        gate.Set();
        var routed = await Task.WhenAll(taskA, taskB);

        Assert.All(routed, item => Assert.NotNull(item));
        Assert.Equal(routed[0]!.Id, routed[1]!.Id);
        Assert.Equal(routed[0]!.ReviewPath, routed[1]!.ReviewPath);

        // Exactly one row exists for the physical file, and it is pending with
        // the audio and its sidecar paired at the reserved destination.
        var rows = firstStore.ListPending()
            .Where(item => string.Equals(item.OriginalPath, source, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var row = Assert.Single(rows);
        Assert.Equal(ReviewStore.StatusPending, row.Status);
        Assert.Equal("audio", File.ReadAllText(row.ReviewPath));
        Assert.Equal("lyrics", File.ReadAllText(Path.ChangeExtension(row.ReviewPath, ".lrc")));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void ReviewStore_MigrationLosers_BecomeUnresolvedAndAreNeverExecuted()
    {
        var store = CreateStore();
        _ = store.ListPending();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var winnerDir = Path.Join(library, "Artist", "Album");
        var loserDir = Path.Join(_root, "library-2", "Artist", "Album");
        var winnerSource = WriteFile(Path.Join(winnerDir, "song.flac"), "winner audio");
        WriteFile(Path.Join(winnerDir, "song.lrc"), "winner lyrics");
        WriteFile(Path.Join(winnerDir, "other.flac"), "other");
        var loserSource = WriteFile(Path.Join(loserDir, "song.flac"), "loser audio");
        var loserSidecar = WriteFile(Path.Join(loserDir, "song.lrc"), "loser lyrics");
        WriteFile(Path.Join(loserDir, "other.flac"), "other");

        ReviewStore.ReviewItem MakeItem(string src) => new()
        {
            Reason = "test flag",
            OriginalPath = src,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var winnerPlan = ReviewRouting.BuildMovePlan(MakeItem(winnerSource), winnerSource, review, library);
        var loserPlan = ReviewRouting.BuildMovePlan(MakeItem(loserSource), loserSource, review, Path.Join(_root, "library-2"));
        var destination = winnerPlan.Operations.Single(op => op.Kind == "audio").DestinationPath;
        Assert.Equal(destination, loserPlan.Operations.Single(op => op.Kind == "audio").DestinationPath);

        var createdWinner = DateTimeOffset.UtcNow.AddMinutes(-30).ToString("O");
        var createdLoser = DateTimeOffset.UtcNow.AddMinutes(-20).ToString("O");
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO review_items (id, status, created_utc, updated_utc, original_path, review_path, flagged_fields_json, move_plan_json)
                VALUES ('item-winner', 'routing', @cw, @cw, @sw, @dest, '[]', @pw),
                       ('item-loser', 'routing', @cl, @cl, @sl, @dest, '[]', @pl);
                DROP TABLE review_move_reservations;
                CREATE TABLE review_move_reservations (
                    destination_path TEXT NOT NULL,
                    item_id TEXT NOT NULL,
                    PRIMARY KEY (destination_path, item_id)
                );
                """;
            command.Parameters.AddWithValue("@cw", createdWinner);
            command.Parameters.AddWithValue("@cl", createdLoser);
            command.Parameters.AddWithValue("@sw", winnerSource);
            command.Parameters.AddWithValue("@sl", loserSource);
            command.Parameters.AddWithValue("@dest", destination);
            command.Parameters.AddWithValue("@pw", ReviewRouting.SerializeMovePlan(winnerPlan));
            command.Parameters.AddWithValue("@pl", ReviewRouting.SerializeMovePlan(loserPlan));
            command.ExecuteNonQuery();

            foreach (var (plan, itemId) in new[] { (winnerPlan, "item-winner"), (loserPlan, "item-loser") })
            {
                foreach (var op in plan.Operations)
                {
                    using var claims = connection.CreateCommand();
                    claims.CommandText = "INSERT INTO review_move_reservations (destination_path, item_id) VALUES (@d, @id);";
                    claims.Parameters.AddWithValue("@d", op.DestinationPath);
                    claims.Parameters.AddWithValue("@id", itemId);
                    claims.ExecuteNonQuery();
                }
            }
        }

        var migrated = CreateStore();
        _ = migrated.ListPending();

        var loser = migrated.GetById("item-loser")!;
        Assert.Equal(ReviewStore.StatusUnresolved, loser.Status);
        Assert.False(string.IsNullOrWhiteSpace(loser.MovePlanJson), "the losing plan is kept for inspection");
        Assert.Equal(ReviewStore.StatusRouting, migrated.GetById("item-winner")!.Status);

        // Reconciliation completes the winner's bundle but never touches the
        // loser's files or the winner's destination on its behalf.
        Assert.True(migrated.ReconcileRouting() >= 1);
        Assert.Equal(ReviewStore.StatusPending, migrated.GetById("item-winner")!.Status);
        Assert.Equal("winner audio", File.ReadAllText(destination));
        Assert.Equal("loser audio", File.ReadAllText(loserSource));
        Assert.Equal("loser lyrics", File.ReadAllText(loserSidecar));
        Assert.Equal(ReviewStore.StatusUnresolved, migrated.GetById("item-loser")!.Status);
    }

    [Fact]
    public void ReconcileRouting_DoesNotExecutePlanWhoseDestinationIsClaimedByAnotherRow()
    {
        var store = CreateStore();
        _ = store.ListPending();
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var dirA = Path.Join(library, "Artist", "Album");
        var dirB = Path.Join(_root, "library-2", "Artist", "Album");
        var sourceA = WriteFile(Path.Join(dirA, "song.flac"), "same audio");
        WriteFile(Path.Join(dirA, "song.lrc"), "same lyrics");
        WriteFile(Path.Join(dirA, "other.flac"), "other");
        var sourceB = WriteFile(Path.Join(dirB, "song.flac"), "same audio");
        var sidecarB = WriteFile(Path.Join(dirB, "song.lrc"), "same lyrics");
        WriteFile(Path.Join(dirB, "other.flac"), "other");

        ReviewStore.ReviewItem MakeItem(string src) => new()
        {
            Reason = "test flag",
            OriginalPath = src,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var planA = ReviewRouting.BuildMovePlan(MakeItem(sourceA), sourceA, review, library);
        var planB = ReviewRouting.BuildMovePlan(MakeItem(sourceB), sourceB, review, Path.Join(_root, "library-2"));
        var destination = planA.Operations.Single(op => op.Kind == "audio").DestinationPath;
        Assert.Equal(destination, planB.Operations.Single(op => op.Kind == "audio").DestinationPath);

        var itemA = MakeItem(sourceA);
        itemA.Id = "item-a";
        itemA.ReviewPath = destination;
        itemA.Status = ReviewStore.StatusRouting;
        var reserved = store.TrySaveReviewRoute(itemA, planA);
        Assert.True(reserved.Reserved);

        // A second routing row with the same recorded destination but no
        // claims (the pre-migration shape), inserted directly.
        var stale = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O");
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO review_items (id, status, created_utc, updated_utc, original_path, review_path, flagged_fields_json, move_plan_json)
                VALUES ('item-b', 'routing', @now, @now, @src, @dest, '[]', @plan);
                UPDATE review_items SET created_utc = @now, updated_utc = @now WHERE id = 'item-a';
                """;
            command.Parameters.AddWithValue("@now", stale);
            command.Parameters.AddWithValue("@src", sourceB);
            command.Parameters.AddWithValue("@dest", destination);
            command.Parameters.AddWithValue("@plan", ReviewRouting.SerializeMovePlan(planB));
            command.ExecuteNonQuery();
        }

        Assert.True(store.ReconcileRouting() >= 1);

        // The claim owner completed; the identical-content loser was blocked
        // by ownership (not by digest), so its source bundle is untouched.
        Assert.Equal(ReviewStore.StatusPending, store.GetById("item-a")!.Status);
        Assert.Equal(ReviewStore.StatusRouting, store.GetById("item-b")!.Status);
        Assert.Equal("same audio", File.ReadAllText(sourceB));
        Assert.Equal("same lyrics", File.ReadAllText(sidecarB));
        Assert.Equal("same audio", File.ReadAllText(destination));
    }

    [Fact]
    public void ExecuteMovePlan_PartialTemporaryCopy_IsDiscardedAndRestaged()
    {
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var content = string.Concat(Enumerable.Repeat("0123456789abcdef", 400));
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), content);
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");

        // Simulate a crash mid-copy: the plan's temporary file holds only a
        // prefix of the source.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.TemporaryPath)!);
        File.WriteAllBytes(audioOperation.TemporaryPath, File.ReadAllBytes(audio)[..100]);

        Assert.True(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal(content, File.ReadAllText(audioOperation.DestinationPath));
        Assert.False(File.Exists(audio));
        Assert.False(File.Exists(audioOperation.TemporaryPath));
    }

    [Fact]
    public void TryRollbackPlan_PartialTemporaryCopy_IsDiscarded()
    {
        var albumDir = Path.Join(_root, "library", "Artist", "Album");
        var content = string.Concat(Enumerable.Repeat("0123456789abcdef", 400));
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), content);
        WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        var stagingDir = Path.Join(_root, "staging-group");

        var plan = ReviewRouting.BuildTrackRelocationPlan(audio, stagingDir);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.TemporaryPath)!);
        File.WriteAllBytes(audioOperation.TemporaryPath, File.ReadAllBytes(audio)[..100]);

        Assert.True(ReviewRouting.TryRollbackPlan(plan, NullLogger.Instance));
        Assert.Equal(content, File.ReadAllText(audio));
        Assert.False(File.Exists(audioOperation.TemporaryPath));
    }

    [Fact]
    public void ExecuteMovePlan_ForeignIdenticalDestinationWithoutMarker_IsRefused()
    {
        var library = Path.Join(_root, "library");
        var review = Path.Join(_root, "review");
        var albumDir = Path.Join(library, "Artist", "Album");
        var audio = WriteFile(Path.Join(albumDir, "song.flac"), "audio");
        var sidecar = WriteFile(Path.Join(albumDir, "song.lrc"), "lyrics");
        WriteFile(Path.Join(albumDir, "other.flac"), "other audio");

        var item = new ReviewStore.ReviewItem
        {
            Reason = "test flag",
            OriginalPath = audio,
            SourceArtist = "Artist",
            SourceAlbum = "Album"
        };
        var plan = ReviewRouting.BuildMovePlan(item, audio, review, library);
        var audioOperation = plan.Operations.Single(operation => operation.Kind == "audio");

        // A foreign file with identical content sits at the destination but
        // this plan never published it (no marker): matching bytes alone are
        // not provenance, so nothing may be retired or moved.
        Directory.CreateDirectory(Path.GetDirectoryName(audioOperation.DestinationPath)!);
        File.Copy(audio, audioOperation.DestinationPath);
        Assert.False(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.Equal("audio", File.ReadAllText(audio));
        Assert.Equal("audio", File.ReadAllText(audioOperation.DestinationPath));
        Assert.True(File.Exists(sidecar));

        // Once this plan's marker exists (its crashed publish), the same
        // destination is accepted and the bundle completes.
        File.WriteAllText(audioOperation.PublicationMarkerPath, "");
        Assert.True(ReviewRouting.ExecuteMovePlan(plan, NullLogger.Instance));
        Assert.False(File.Exists(audio));
        Assert.True(File.Exists(Path.Join(review, "Artist", "Album", "song.lrc")));
    }

    [Fact]
    public void ReturnAndDisregardClaims_AreMutuallyExclusive()
    {
        var store = CreateStore();
        var item = store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Status = ReviewStore.StatusPending,
            Reason = "flagged",
            ReviewPath = Path.Join(_root, "review", "a.flac")
        });

        Assert.True(store.TrySetDisregardPlan(item.Id, "{\"plan\":1}"));
        Assert.False(store.TrySetDisregardPlan(item.Id, "{\"plan\":2}"),
            "a second, different disregard plan cannot replace the claim");
        Assert.False(store.TryClaimReturnGroup([item.Id], "revret-x", out var error),
            "a disregard-claimed row cannot be claimed for return");
        Assert.Contains("disregarded", error!, StringComparison.Ordinal);

        var item2 = store.UpsertFlagged(new ReviewStore.ReviewItem
        {
            Status = ReviewStore.StatusPending,
            Reason = "flagged",
            ReviewPath = Path.Join(_root, "review", "b.flac")
        });
        Assert.True(store.TryClaimReturnGroup([item2.Id], "revret-y", out _));
        Assert.False(store.TrySetDisregardPlan(item2.Id, "{\"plan\":3}"),
            "a return-claimed row cannot be claimed for disregard");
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
