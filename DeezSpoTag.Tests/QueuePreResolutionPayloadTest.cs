using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class QueuePreResolutionPayloadTest
{
    [Theory]
    [InlineData("qobuz", "{\"ResolutionStatus\":\"resolved\",\"ResolvedEngine\":\"tidal\",\"TidalId\":\"50383\"}", false)]
    [InlineData("qobuz", "{\"ResolutionStatus\":\"resolved\",\"QobuzId\":\"196087\"}", true)]
    [InlineData("qobuz", "{\"ResolutionStatus\":\"resolved\",\"SourceUrl\":\"https://play.qobuz.com/track/196087\"}", true)]
    [InlineData("qobuz", "{\"ResolutionStatus\":\"resolved\",\"SourceUrl\":\"https://www.deezer.com/track/196087\"}", false)]
    [InlineData("deezer", "{\"ResolutionStatus\":\"resolved\",\"DeezerId\":\"12345\"}", true)]
    [InlineData("deezer", "{\"ResolutionStatus\":\"resolved\",\"SourceUrl\":\"https://www.deezer.com/track/12345\"}", true)]
    [InlineData("deezer", "{\"ResolutionStatus\":\"resolved\",\"Title\":\"Song\"}", false)]
    [InlineData("deezer", "{\"ResolutionStatus\":\"resolved\",\"ResolvedEngine\":\"qobuz\",\"QobuzId\":\"196087\"}", false)]
    [InlineData("deezer", "{\"ResolutionStatus\":\"resolved\",\"SourceUrl\":\"https://www.deezer.com/episode/770488\"}", true)]
    public void ResolvedQueueItem_RequiresIdentityForItsCurrentEngine(string engine, string json, bool expected)
    {
        var method = typeof(QueuePreResolutionPayload).GetMethod("HasUsableResolvedIdentity");
        Assert.NotNull(method);
        Assert.Equal(expected, (bool)method.Invoke(null, new object[] { JsonNode.Parse(json)!.AsObject(), engine })!);
    }

    [Fact]
    public void ParseOrEmpty_ReturnsEmptyObjectForInvalidJson()
    {
        var payload = QueuePreResolutionPayload.ParseOrEmpty("{not valid");

        Assert.Empty(payload);
        Assert.Equal(QueuePreResolutionPayload.Pending, QueuePreResolutionPayload.ReadStatus(payload));
    }

    [Fact]
    public void MarkResolving_WritesStatusStartedAtAndClearsError()
    {
        var now = DateTimeOffset.Parse("2026-05-08T08:00:00Z");
        var payload = new JsonObject
        {
            ["ResolutionError"] = "old"
        };

        QueuePreResolutionPayload.MarkResolving(payload, now);

        Assert.True(QueuePreResolutionPayload.IsResolving(payload));
        Assert.Equal(string.Empty, payload["ResolutionError"]?.ToString());
        Assert.Equal(string.Empty, payload["resolutionError"]?.ToString());
        Assert.Equal(now, DateTimeOffset.Parse(payload["ResolutionStartedAtUtc"]?.ToString() ?? string.Empty));
    }

    [Fact]
    public void ApplyResolved_WritesEngineSourceQualityAutoIndexAndFallbackPlan()
    {
        var now = DateTimeOffset.Parse("2026-05-08T09:00:00Z");
        var payload = new JsonObject();
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "27", Array.Empty<string>(), "direct_url")
        };

        QueuePreResolutionPayload.ApplyResolved(
            payload,
            new QueuePreResolutionPayload.ResolutionResult(
                "qobuz",
                "https://play.qobuz.com/track/123",
                "27",
                2,
                plan,
                null,
                Isrc: "QT3F22565438",
                DeezerId: "359542303",
                SpotifyId: "spotify-track",
                AppleId: "apple-track",
                QobuzId: "123",
                TidalId: "456",
                AmazonId: "B0TEST1234",
                DurationMs: 205000,
                DestinationFolderId: 1,
                ContentType: "stereo"),
            now);

        Assert.True(QueuePreResolutionPayload.IsResolved(payload));
        Assert.Equal("qobuz", QueuePreResolutionPayload.ReadResolvedEngine(payload));
        Assert.Equal("qobuz", payload["Engine"]?.ToString());
        Assert.Equal("https://play.qobuz.com/track/123", QueuePreResolutionPayload.ReadResolvedSourceUrl(payload));
        Assert.Equal("https://play.qobuz.com/track/123", payload["SourceUrl"]?.ToString());
        Assert.Equal("27", payload["Quality"]?.ToString());
        Assert.Equal("QT3F22565438", payload["Isrc"]?.ToString());
        Assert.Equal("359542303", payload["DeezerId"]?.ToString());
        Assert.Equal("spotify-track", payload["SpotifyId"]?.ToString());
        Assert.Equal("apple-track", payload["AppleId"]?.ToString());
        Assert.Equal("123", payload["QobuzId"]?.ToString());
        Assert.Equal("123", payload["qobuzId"]?.ToString());
        Assert.Equal("456", payload["TidalId"]?.ToString());
        Assert.Equal("456", payload["tidalId"]?.ToString());
        Assert.Equal("B0TEST1234", payload["AmazonId"]?.ToString());
        Assert.Equal("B0TEST1234", payload["amazonId"]?.ToString());
        Assert.Equal("205000", payload["DurationMs"]?.ToString());
        Assert.Equal("205", payload["DurationSeconds"]?.ToString());
        Assert.Equal("205", payload["durationSeconds"]?.ToString());
        Assert.Equal("1", payload["DestinationFolderId"]?.ToString());
        Assert.Equal("stereo", payload["ContentType"]?.ToString());
        Assert.Equal("0", payload["AutoIndex"]?.ToString());
        Assert.IsType<JsonArray>(payload["FallbackPlan"]);
        Assert.IsType<JsonArray>(payload["fallbackPlan"]);
        Assert.Equal(now, QueuePreResolutionPayload.ReadResolvedAt(payload));
    }

    [Fact]
    public void ApplyResolved_RepairsQualityAndIndexToTheSamePersistedPlanStep()
    {
        var payload = new JsonObject();
        var plan = new List<FallbackPlanStep>
        {
            new("step-0", "qobuz", "7", [], "direct_url"),
            new("step-1", "tidal", "HI_RES", [], "direct_url"),
            new("step-2", "amazon", "ULTRA_HD_FLAC", [], "direct_url"),
            new("step-3", "qobuz", "6", [], "direct_url")
        };

        QueuePreResolutionPayload.ApplyResolved(
            payload,
            new QueuePreResolutionPayload.ResolutionResult(
                "qobuz",
                "https://play.qobuz.com/track/123",
                "6",
                0,
                plan,
                null),
            DateTimeOffset.UtcNow);

        Assert.Equal("6", payload["Quality"]?.ToString());
        Assert.Equal("3", payload["AutoIndex"]?.ToString());
        Assert.Equal("3", payload["ResolvedAutoIndex"]?.ToString());
    }

    [Theory]
    [InlineData("deezer")]
    [InlineData("apple")]
    [InlineData("tidal")]
    [InlineData("qobuz")]
    [InlineData("amazon")]
    public void ApplyResolved_PreservesCompleteResolvedMetadataForEveryEngine(string engine)
    {
        var payload = new JsonObject
        {
            ["Title"] = "Existing title",
            ["title"] = "Existing title",
            ["SourceService"] = "boomplay",
            ["sourceService"] = "boomplay"
        };
        var metadata = new QueuePreResolutionPayload.ResolvedMetadata(
            Title: "Resolved title",
            Artist: "Resolved artist",
            Album: "Resolved album",
            AlbumArtist: "Resolved album artist",
            Cover: "https://images.example.test/cover.jpg",
            Genres: new[] { "Afrobeats", "Pop" },
            Label: "Resolved label",
            Copyright: "Resolved copyright",
            Explicit: true,
            Composer: "Resolved composer",
            ReleaseDate: "2026-07-21",
            TrackNumber: 3,
            DiscNumber: 1,
            TrackTotal: 12,
            DiscTotal: 1,
            Url: "https://example.test/track",
            Barcode: "123456789012",
            Tempo: 110.5,
            MusicKey: "8A");

        QueuePreResolutionPayload.ApplyResolved(
            payload,
            new QueuePreResolutionPayload.ResolutionResult(
                engine,
                $"https://example.test/{engine}/track",
                "lossless",
                0,
                Array.Empty<FallbackPlanStep>(),
                null,
                Metadata: metadata),
            DateTimeOffset.Parse("2026-07-21T12:00:00Z"));

        Assert.Equal("Resolved title", payload["Title"]?.ToString());
        Assert.Equal("Resolved artist", payload["Artist"]?.ToString());
        Assert.Equal("Resolved album", payload["Album"]?.ToString());
        Assert.Equal("Resolved album artist", payload["AlbumArtist"]?.ToString());
        Assert.Equal("https://images.example.test/cover.jpg", payload["Cover"]?.ToString());
        Assert.Equal("https://images.example.test/cover.jpg", payload["cover"]?.ToString());
        Assert.Equal("Resolved label", payload["Label"]?.ToString());
        Assert.True(payload["Explicit"]?.GetValue<bool>());
        Assert.Equal("3", payload["TrackNumber"]?.ToString());
        Assert.Equal(110.5, payload["Tempo"]?.GetValue<double>());
        Assert.Equal("8A", payload["MusicKey"]?.ToString());
        Assert.Equal(2, payload["Genres"]?.AsArray().Count);
        Assert.Equal("boomplay", payload["SourceService"]?.ToString());
        Assert.Equal("boomplay", payload["sourceService"]?.ToString());
    }

    [Fact]
    public void ApplyResolved_DoesNotEraseExistingMetadataWhenResolvedValuesAreEmpty()
    {
        var payload = new JsonObject
        {
            ["Cover"] = "https://images.example.test/existing.jpg",
            ["cover"] = "https://images.example.test/existing.jpg",
            ["Label"] = "Existing label"
        };

        QueuePreResolutionPayload.ApplyResolved(
            payload,
            new QueuePreResolutionPayload.ResolutionResult(
                "deezer",
                "https://www.deezer.com/track/1",
                "lossless",
                0,
                Array.Empty<FallbackPlanStep>(),
                null,
                Metadata: new QueuePreResolutionPayload.ResolvedMetadata(Cover: "", Label: null)),
            DateTimeOffset.Parse("2026-07-21T12:00:00Z"));

        Assert.Equal("https://images.example.test/existing.jpg", payload["Cover"]?.ToString());
        Assert.Equal("Existing label", payload["Label"]?.ToString());
    }

    [Fact]
    public void ApplyFailed_EnforcesRetryCooldown()
    {
        var now = DateTimeOffset.Parse("2026-05-08T10:00:00Z");
        var payload = new JsonObject();

        QueuePreResolutionPayload.ApplyFailed(payload, "temporary", now.AddSeconds(-30));

        Assert.Equal(QueuePreResolutionPayload.Failed, QueuePreResolutionPayload.ReadStatus(payload));
        Assert.True(QueuePreResolutionPayload.IsFailedOnCooldown(payload, TimeSpan.FromMinutes(2), now));
        Assert.False(QueuePreResolutionPayload.IsFailedOnCooldown(payload, TimeSpan.FromSeconds(10), now));
    }

    [Fact]
    public void FailedResolution_PreservesAcceptedIdentityEvidenceWithoutResolvingAudio()
    {
        var payload = new JsonObject
        {
            ["Engine"] = "qobuz",
            ["Quality"] = "7"
        };
        var result = new QueuePreResolutionPayload.ResolutionResult(
            "qobuz", null, null, null, null, "audio unavailable",
            Isrc: "QT3F22565438",
            DeezerId: "359542303",
            SpotifyId: "spotify-track",
            AppleId: "386702322",
            AppleAlbumName: "Come Over (Major Riddim)",
            AppleArtistName: "Lutan Fyah",
            AppleIsrc: "US4R31007646",
            AppleDurationMs: 191797,
            QobuzId: "123",
            TidalId: "456",
            AmazonId: "B0TEST1234");

        // Exact failed-path operation order, with the shared identity-only writer added.
        QueuePreResolutionPayload.ApplyIdentityEvidence(payload, result);
        QueuePreResolutionPayload.ApplyHistory(payload, result);
        QueuePreResolutionPayload.ApplyFailed(payload, result.Error!, DateTimeOffset.UtcNow);

        Assert.Equal("386702322", payload["AppleId"]?.ToString());
        Assert.Equal("386702322", payload["appleId"]?.ToString());
        Assert.Equal("US4R31007646", payload["AppleIsrc"]?.ToString());
        Assert.Equal("Come Over (Major Riddim)", payload["AppleAlbumName"]?.ToString());
        Assert.Equal("191797", payload["AppleDurationMs"]?.ToString());
        Assert.Equal("spotify-track", payload["SpotifyId"]?.ToString());
        Assert.Equal("359542303", payload["DeezerId"]?.ToString());
        Assert.Equal("123", payload["QobuzId"]?.ToString());
        Assert.Equal("456", payload["TidalId"]?.ToString());
        Assert.Equal("B0TEST1234", payload["AmazonId"]?.ToString());
        Assert.Equal(QueuePreResolutionPayload.Failed, QueuePreResolutionPayload.ReadStatus(payload));
        Assert.Equal("audio unavailable", payload["ResolutionError"]?.ToString());
        Assert.Equal("qobuz", payload["Engine"]?.ToString());
        Assert.Equal("7", payload["Quality"]?.ToString());
        Assert.Null(QueuePreResolutionPayload.ReadResolvedAt(payload));
    }

    [Fact]
    public void RepeatedGenerationsDoNotDeduplicateEachOther()
    {
        var payload = new JsonObject();
        var previous = new FallbackAttempt("step-0", "skipped", "identity_unresolved",
            "qobuz quality=7: qobuz-unresolved", Generation: 10);
        var history = new List<FallbackAttempt> { previous };
        payload["FallbackHistory"] = System.Text.Json.JsonSerializer.SerializeToNode(history);

        var result = new QueuePreResolutionPayload.ResolutionResult(
            "qobuz", null, null, null, null, "still missing",
            FallbackHistory: [new FallbackAttempt("step-0", "skipped", "identity_unresolved",
                "qobuz quality=7: qobuz-unresolved", Generation: 11)]);
        QueuePreResolutionPayload.ApplyHistory(payload, result);

        var persisted = System.Text.Json.JsonSerializer.Deserialize<List<FallbackAttempt>>(
            payload["FallbackHistory"]!.ToJsonString())!;
        Assert.Equal(2, persisted.Count);
        Assert.Contains(persisted, attempt => attempt.Generation == 10);
        Assert.Contains(persisted, attempt => attempt.Generation == 11);
    }

    [Fact]
    public void ApplyResolved_FallbackSeedMappedResult_NeverOverwritesRequestedEdition()
    {
        var candidate = new FallbackSeedMappedCandidate(
            "qobuz", "888000", "https://play.qobuz.com/track/888000", "step-0", "27");
        var payload = new JsonObject
        {
            ["SourceUrl"] = "https://open.spotify.com/track/original",
            ["ResolvedSourceUrl"] = "https://open.spotify.com/track/original",
            ["DeezerId"] = "456",
            ["QobuzId"] = "111222",
            ["Title"] = "Requested Title",
            ["Album"] = "Requested Album",
            ["AutoIndex"] = 0
        };
        var result = new QueuePreResolutionPayload.ResolutionResult(
            Engine: "qobuz",
            SourceUrl: null,
            Quality: "27",
            AutoIndex: 0,
            FallbackPlan:
            [
                new FallbackPlanStep("step-0", "qobuz", "27", [], "isrc")
            ],
            Error: null,
            FallbackSeedCatalog: "deezer",
            FallbackSeedId: "777000",
            FallbackSeedUrl: "https://www.deezer.com/track/777000",
            FallbackSeedTitle: "Track",
            FallbackSeedArtist: "Artist",
            FallbackSeedAlbum: "The Album",
            FallbackSeedGeneration: 0,
            FallbackSeedTriedKeys: ["deezer:777000"],
            FallbackSeedMappedCandidates: [candidate],
            FallbackSeedAttemptedStepIds: ["step-0"],
            FallbackSeedMappedEngine: "qobuz",
            FallbackSeedMappedId: "888000",
            FallbackSeedMappedUrl: "https://play.qobuz.com/track/888000",
            FallbackSeedMappedStepId: "step-0");

        QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);

        Assert.Equal("https://open.spotify.com/track/original", payload["SourceUrl"]?.ToString());
        Assert.Equal("https://open.spotify.com/track/original", payload["ResolvedSourceUrl"]?.ToString());
        Assert.Equal("456", payload["DeezerId"]?.ToString());
        Assert.Equal("111222", payload["QobuzId"]?.ToString());
        Assert.Equal("Requested Title", payload["Title"]?.ToString());
        Assert.Equal("Requested Album", payload["Album"]?.ToString());
        Assert.Equal("deezer", QueuePreResolutionPayload.ReadFallbackSeedCatalog(payload));
        Assert.Equal("777000", QueuePreResolutionPayload.ReadFallbackSeedId(payload));
        Assert.Equal("888000", QueuePreResolutionPayload.ReadFallbackSeedMappedId(payload));
        Assert.True(QueuePreResolutionPayload.HasUsableResolvedIdentity(payload, "qobuz"));
        var candidates = QueuePreResolutionPayload.ReadFallbackSeedMappedCandidates(payload);
        var persisted = Assert.Single(candidates);
        Assert.Equal("888000", persisted.Id);
        Assert.Equal("step-0", persisted.StepId);
    }

    [Fact]
    public void ApplyResolved_OrdinaryResult_ClearsFallbackSeedState()
    {
        var payload = new JsonObject
        {
            ["FallbackSeedCatalog"] = "deezer",
            ["FallbackSeedId"] = "777000",
            ["FallbackSeedMappedEngine"] = "qobuz",
            ["FallbackSeedMappedId"] = "888000"
        };
        var result = new QueuePreResolutionPayload.ResolutionResult(
            "qobuz", "https://play.qobuz.com/track/999000", "27", 0, null, null);

        QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);

        Assert.Equal(string.Empty, payload["FallbackSeedCatalog"]?.ToString());
        Assert.Equal(string.Empty, payload["FallbackSeedMappedId"]?.ToString());
        Assert.Empty(QueuePreResolutionPayload.ReadFallbackSeedMappedCandidates(payload));
    }

    [Fact]
    public void ApplyResolved_MatrixOutcomesRoundTripAndSurviveOrdinaryResults()
    {
        var payload = new JsonObject();
        var result = new QueuePreResolutionPayload.ResolutionResult(
            "tidal", "https://listen.tidal.com/track/557456519", "LOSSLESS", 0, null, null,
            MatrixOutcomes:
            [
                new MatrixPlatformOutcome("qobuz", MatrixPlatformOutcome.CompletedEmpty),
                new MatrixPlatformOutcome("tidal", MatrixPlatformOutcome.Resolved),
                new MatrixPlatformOutcome("amazon", MatrixPlatformOutcome.Failed, "provider_timeout")
            ]);

        QueuePreResolutionPayload.ApplyResolved(payload, result, DateTimeOffset.UtcNow);

        var outcomes = QueuePreResolutionPayload.ReadMatrixOutcomes(payload);
        Assert.Equal(3, outcomes.Count);
        Assert.Equal(MatrixPlatformOutcome.CompletedEmpty,
            QueuePreResolutionPayload.ReadMatrixOutcome(payload, "qobuz")!.Status);
        Assert.Equal(FallbackFailureClassifier.Unavailable,
            QueuePreResolutionPayload.MatrixOutcomeErrorClass(
                QueuePreResolutionPayload.ReadMatrixOutcome(payload, "qobuz")));
        Assert.Equal(FallbackFailureClassifier.ProviderTimeout,
            QueuePreResolutionPayload.MatrixOutcomeErrorClass(
                QueuePreResolutionPayload.ReadMatrixOutcome(payload, "amazon")));
        Assert.Equal(FallbackFailureClassifier.IdentityUnresolved,
            QueuePreResolutionPayload.MatrixOutcomeErrorClass(null));

        // A later ordinary result carries no outcomes and must not erase the record:
        // retries keep deciding from the original matrix answers.
        var ordinary = new QueuePreResolutionPayload.ResolutionResult(
            "tidal", "https://listen.tidal.com/track/557456519", "LOSSLESS", 0, null, null);
        QueuePreResolutionPayload.ApplyIdentityEvidence(payload, ordinary);
        Assert.Equal(3, QueuePreResolutionPayload.ReadMatrixOutcomes(payload).Count);
    }

    [Fact]
    public void RequestBuilders_MappedSeedSuppliesAudioIdentityAndKeepsRequestedMetadata()
    {
        var settings = new DeezSpoTagSettings();

        var qobuz = new QobuzQueueItem
        {
            Title = "Requested Title", Artist = "Artist", Album = "Requested Album",
            Quality = "27", QobuzId = "111222", SourceUrl = "https://open.spotify.com/track/original",
            FallbackPlan = [new("step-0", "qobuz", "27", [], "isrc")], AutoIndex = 0
        };
        qobuz.SelectFallbackSeedMappedCandidate(new FallbackSeedMappedCandidate(
            "qobuz", "888000", "https://play.qobuz.com/track/888000", "step-0", "27"));
        var qobuzRequest = QobuzRequestBuilder.BuildRequest(qobuz, settings);
        Assert.Equal("888000", qobuzRequest.QobuzId);
        Assert.Equal("https://play.qobuz.com/track/888000", qobuzRequest.TrackUrl);
        Assert.Equal("Requested Title", qobuzRequest.TrackName);
        Assert.Equal("Requested Album", qobuzRequest.AlbumName);
        Assert.Equal("111222", qobuz.QobuzId);

        var tidal = new TidalQueueItem
        {
            Title = "Requested Title", Artist = "Artist", Album = "Requested Album",
            Quality = "LOSSLESS", TidalId = "111", SourceUrl = "https://open.spotify.com/track/original",
            FallbackPlan = [new("step-0", "tidal", "LOSSLESS", [], "isrc")], AutoIndex = 0
        };
        tidal.SelectFallbackSeedMappedCandidate(new FallbackSeedMappedCandidate(
            "tidal", "999000", "https://tidal.com/browse/track/999000", "step-0", "LOSSLESS"));
        var tidalRequest = TidalRequestBuilder.BuildRequest(tidal, settings);
        Assert.Equal("999000", tidalRequest.TidalId);
        Assert.Equal("https://tidal.com/browse/track/999000", tidalRequest.ServiceUrl);
        Assert.Equal("Requested Album", tidalRequest.AlbumName);
        Assert.Equal("111", tidal.TidalId);

        var amazon = new AmazonQueueItem
        {
            Title = "Requested Title", Artist = "Artist", Album = "Requested Album",
            Quality = "ULTRA_HD_FLAC", AmazonId = "B000ORIGINAL", SourceUrl = "https://open.spotify.com/track/original",
            FallbackPlan = [new("step-0", "amazon", "ULTRA_HD_FLAC", [], "mapped_url")], AutoIndex = 0
        };
        amazon.SelectFallbackSeedMappedCandidate(new FallbackSeedMappedCandidate(
            "amazon", "B000MAPPED1", "https://music.amazon.com/tracks/B000MAPPED1", "step-0", "ULTRA_HD_FLAC"));
        var amazonRequest = AmazonRequestBuilder.BuildRequest(amazon, settings);
        Assert.Equal("B000MAPPED1", amazonRequest.AmazonId);
        Assert.Equal("https://music.amazon.com/tracks/B000MAPPED1", amazonRequest.ServiceUrl);
        Assert.Equal("Requested Album", amazonRequest.AlbumName);
        Assert.Equal("B000ORIGINAL", amazon.AmazonId);

        var apple = new AppleQueueItem
        {
            Title = "Requested Title", Artist = "Artist", Album = "Requested Album",
            Quality = "ALAC", AppleId = "111222333", SourceUrl = "https://open.spotify.com/track/original",
            FallbackPlan = [new("step-0", "apple", "ALAC", [], "isrc")], AutoIndex = 0
        };
        apple.SelectFallbackSeedMappedCandidate(new FallbackSeedMappedCandidate(
            "apple", "444555666", "https://music.apple.com/us/song/444555666?i=444555666", "step-0", "ALAC"));
        var appleRequest = AppleRequestBuilder.BuildRequest(apple, settings);
        Assert.Equal("444555666", appleRequest.AppleId);
        Assert.Equal("https://music.apple.com/us/song/444555666?i=444555666", appleRequest.ServiceUrl);
        Assert.Equal("Requested Album", appleRequest.AlbumName);
        Assert.Equal("111222333", apple.AppleId);
    }

    // ------------------------------------------------------------ matrix preparation evidence

    [Fact]
    public void TryMarkFallbackSeedReservation_SecondSameGenerationMarkIsRejectedAndClearRestores()
    {
        var payload = new JsonObject();
        Assert.True(QueuePreResolutionPayload.TryMarkFallbackSeedReservation(payload, 2, DateTimeOffset.UtcNow));
        Assert.False(QueuePreResolutionPayload.TryMarkFallbackSeedReservation(payload, 2, DateTimeOffset.UtcNow));
        Assert.Equal(2, QueuePreResolutionPayload.ReadFallbackSeedReservation(payload)!.Generation);

        Assert.True(QueuePreResolutionPayload.ClearFallbackSeedReservation(payload, 2));
        Assert.Null(QueuePreResolutionPayload.ReadFallbackSeedReservation(payload));
        Assert.False(QueuePreResolutionPayload.ClearFallbackSeedReservation(payload, 2));
    }

    [Fact]
    public void EnsureRecordingRevision_LegacyRevisionGainsFactsFingerprintWithoutRotating()
    {
        var payload = new JsonObject { ["RecordingRevision"] = "rev-legacy", ["Title"] = "Song" };

        var revision = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        Assert.Equal("rev-legacy", revision);
        // A legacy row records its facts fingerprint but keeps its existing token.
        Assert.NotNull(QueuePreResolutionPayload.ReadRecordingRevisionFacts(payload));
        Assert.Equal("rev-legacy", QueuePreResolutionPayload.ReadRecordingRevision(payload));
    }

    [Fact]
    public void EnsureRecordingRevision_PreparationFilledIdsDoNotRotate()
    {
        var payload = new JsonObject { ["Title"] = "Song", ["Artist"] = "Artist" };
        var first = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        var resolution = TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
            "deezer", null, "Song", "Artist", "Album", null, null));
        QueuePreResolutionPayload.ApplyMatrixPreparation(
            payload,
            new MatrixPreparationProgress(resolution with { QobuzId = "123", TidalId = "456", AmazonId = "B0X" }),
            DateTimeOffset.UtcNow);
        var second = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        // Provider identities are preparation outputs: they sharpen flights but never rotate
        // a frozen revision.
        Assert.Equal(first, second);
        Assert.Equal(first, QueuePreResolutionPayload.ReadRecordingRevision(payload));
    }

    [Fact]
    public void EnsureRecordingRevision_IsrcFilledByPreparationDoesNotRotate()
    {
        var payload = new JsonObject { ["Title"] = "Song", ["Artist"] = "Artist" };
        var first = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        var resolution = TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
            "deezer", null, "Song", "Artist", "Album", "ISRCNEW123", null));
        QueuePreResolutionPayload.ApplyMatrixPreparation(
            payload,
            new MatrixPreparationProgress(resolution with { Isrc = "ISRCNEW123" }),
            DateTimeOffset.UtcNow);
        var second = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        Assert.Equal(first, second);
    }

    [Fact]
    public void EnsureRecordingRevision_ChangedFactsRotateTheToken()
    {
        var payload = new JsonObject { ["Title"] = "Song", ["Artist"] = "Artist", ["DurationSeconds"] = 180 };
        var first = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        payload["Title"] = "Renamed Song";
        var second = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        Assert.NotEqual(first, second);
        Assert.Equal(second, QueuePreResolutionPayload.ReadRecordingRevision(payload));
    }

    [Fact]
    public void EnsureRecordingRevision_DerivesStableTokenAndPersistsIt()
    {
        var payload = new JsonObject
        {
            ["SourceUrl"] = "https://www.deezer.com/track/4456225102",
            ["Isrc"] = "USA2P2699533",
            ["DeezerId"] = "4456225102"
        };

        var first = QueuePreResolutionPayload.EnsureRecordingRevision(payload);
        var second = QueuePreResolutionPayload.EnsureRecordingRevision(payload);

        Assert.False(string.IsNullOrWhiteSpace(first));
        Assert.Equal(first, second);
        Assert.Equal(first, QueuePreResolutionPayload.ReadRecordingRevision(payload));
    }

    [Fact]
    public void EnsureRecordingRevision_DiffersForADifferentRecording()
    {
        var a = new JsonObject { ["Isrc"] = "USA2P2699533", ["DeezerId"] = "4456225102" };
        var b = new JsonObject { ["Isrc"] = "QZW9K2623329", ["DeezerId"] = "4467821532" };

        Assert.NotEqual(
            QueuePreResolutionPayload.EnsureRecordingRevision(a),
            QueuePreResolutionPayload.EnsureRecordingRevision(b));
    }

    [Fact]
    public void EnsureRecordingRevision_DiffersBySourceAnchorWhenMetadataMatches()
    {
        var a = new JsonObject
        {
            ["Title"] = "Same", ["Artist"] = "Artist", ["DurationSeconds"] = 180, ["DeezerId"] = "111"
        };
        var b = new JsonObject
        {
            ["Title"] = "Same", ["Artist"] = "Artist", ["DurationSeconds"] = 180, ["DeezerId"] = "222"
        };

        // Identical metadata and no ISRC: the source identity still separates the recordings.
        Assert.NotEqual(
            QueuePreResolutionPayload.EnsureRecordingRevision(a),
            QueuePreResolutionPayload.EnsureRecordingRevision(b));
    }

    [Fact]
    public void ApplyMatrixPreparation_WritesValidatedIdentityAndStageWithoutTouchingResolution()
    {
        var now = DateTimeOffset.Parse("2026-12-20T08:00:00Z");
        var payload = new JsonObject
        {
            ["RecordingRevision"] = "rev-1",
            ["ResolutionStatus"] = "pending",
            ["SpotifyId"] = "1XkM4rDtS1Jd5ZYFYRndAI",
            ["DisplayCoverUrl"] = "https://cdn.example/owned.jpg"
        };
        var resolution = TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/2236149137", "Natamani", "Mb Dogg", "Akili yangu",
            "QZHN82398772", 235000))
            with { QobuzId = "999", AppleId = "apple-1", TidalId = "777", AmazonId = "B0TEST1234" };

        QueuePreResolutionPayload.ApplyMatrixPreparation(
            payload,
            new MatrixPreparationProgress(
                resolution,
                [new MatrixPlatformOutcome("qobuz", MatrixPlatformOutcome.Resolved)],
                QueuePreResolutionPayload.OriginalPassComplete),
            now);

        Assert.Equal("1XkM4rDtS1Jd5ZYFYRndAI", payload["SpotifyId"]?.ToString());
        Assert.Equal("999", payload["QobuzId"]?.ToString());
        Assert.Equal("apple-1", payload["AppleId"]?.ToString());
        Assert.Equal("777", payload["TidalId"]?.ToString());
        Assert.Equal("B0TEST1234", payload["AmazonId"]?.ToString());
        Assert.Equal(QueuePreResolutionPayload.OriginalPassComplete, QueuePreResolutionPayload.ReadPreparationStage(payload));
        Assert.Equal(now, QueuePreResolutionPayload.ReadPreparationUpdatedAt(payload));
        // Resolution status and artwork ownership belong to other writers.
        Assert.Equal("pending", payload["ResolutionStatus"]?.ToString());
        Assert.Equal("https://cdn.example/owned.jpg", payload["DisplayCoverUrl"]?.ToString());
    }

    [Fact]
    public void ApplyMatrixPreparation_NeverDowngradesResolvedOutcomeOrRegressesStage()
    {
        var now = DateTimeOffset.Parse("2026-12-20T08:00:00Z");
        var payload = new JsonObject
        {
            ["RecordingRevision"] = "rev-2",
            ["MatrixOutcomes"] = new JsonArray(new JsonObject
            {
                ["Platform"] = "qobuz",
                ["Status"] = MatrixPlatformOutcome.Resolved
            }),
            ["IdentityPreparationStage"] = QueuePreResolutionPayload.MetadataRecoveryComplete
        };
        var resolution = TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
            "deezer", null, "Song", "Artist", "Album", null, 180000)) with { QobuzId = "123" };

        QueuePreResolutionPayload.ApplyMatrixPreparation(
            payload,
            new MatrixPreparationProgress(
                resolution,
                [new MatrixPlatformOutcome("qobuz", MatrixPlatformOutcome.CompletedEmpty)],
                QueuePreResolutionPayload.OriginalPassComplete),
            now);

        Assert.Equal(MatrixPlatformOutcome.Resolved,
            QueuePreResolutionPayload.ReadMatrixOutcome(payload, "qobuz")!.Status);
        Assert.Equal(QueuePreResolutionPayload.MetadataRecoveryComplete,
            QueuePreResolutionPayload.ReadPreparationStage(payload));
    }

    [Fact]
    public void ApplyMatrixPreparation_NeverAttachesAnotherTidalsQualityFacts()
    {
        var now = DateTimeOffset.Parse("2026-12-20T08:00:00Z");
        var payload = new JsonObject
        {
            ["TidalId"] = "111",
            ["TidalAudioQuality"] = "LOSSLESS",
            ["TidalMediaTags"] = new JsonArray("DOLBY_ATMOS")
        };
        var resolution = TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
            "deezer", null, "Song", "Artist", "Album", "ISRC", 180000))
            with
            {
                TidalId = "222",
                TidalAudioQuality = "HI_RES",
                TidalMediaTags = ["HIRES_LOSSLESS"]
            };

        QueuePreResolutionPayload.ApplyMatrixPreparation(
            payload,
            new MatrixPreparationProgress(resolution),
            now);

        // The saved Tidal recording wins the merge, so the other recording's facts must not
        // be attached to it.
        Assert.Equal("111", payload["TidalId"]?.ToString());
        Assert.Equal("LOSSLESS", payload["TidalAudioQuality"]?.ToString());
        Assert.Equal("DOLBY_ATMOS", payload["TidalMediaTags"]!.AsArray()[0]!.ToString());
    }

    [Fact]
    public void ApplyMatrixPreparation_OperationalFailureNeverErasesConclusiveEvidence()
    {
        var now = DateTimeOffset.Parse("2026-12-20T08:00:00Z");
        var payload = new JsonObject
        {
            ["MatrixOutcomes"] = new JsonArray(
                new JsonObject { ["Platform"] = "qobuz", ["Status"] = MatrixPlatformOutcome.CompletedEmpty },
                new JsonObject { ["Platform"] = "tidal", ["Status"] = MatrixPlatformOutcome.Resolved },
                new JsonObject { ["Platform"] = "amazon", ["Status"] = MatrixPlatformOutcome.CompletedQualityUnavailable })
        };
        var resolution = TrackIdentityResolution.Empty(new TrackIdentityResolutionRequest(
            "deezer", null, "Song", "Artist", "Album", "ISRC", 180000));

        QueuePreResolutionPayload.ApplyMatrixPreparation(
            payload,
            new MatrixPreparationProgress(
                resolution,
                [
                    new MatrixPlatformOutcome("qobuz", MatrixPlatformOutcome.Failed, "provider_timeout"),
                    new MatrixPlatformOutcome("tidal", MatrixPlatformOutcome.Failed, "provider_timeout"),
                    new MatrixPlatformOutcome("amazon", MatrixPlatformOutcome.Unknown),
                    new MatrixPlatformOutcome("deezer", MatrixPlatformOutcome.Failed, "provider_timeout")
                ]),
            now);

        Assert.Equal(MatrixPlatformOutcome.CompletedEmpty,
            QueuePreResolutionPayload.ReadMatrixOutcome(payload, "qobuz")!.Status);
        Assert.Equal(MatrixPlatformOutcome.Resolved,
            QueuePreResolutionPayload.ReadMatrixOutcome(payload, "tidal")!.Status);
        Assert.Equal(MatrixPlatformOutcome.CompletedQualityUnavailable,
            QueuePreResolutionPayload.ReadMatrixOutcome(payload, "amazon")!.Status);
        // A platform with no prior evidence still records the operational failure.
        Assert.Equal(MatrixPlatformOutcome.Failed,
            QueuePreResolutionPayload.ReadMatrixOutcome(payload, "deezer")!.Status);
    }

    [Fact]
    public void ReadPreparationStage_IsEmptyForLegacyPayloadsWithoutErasingEvidence()
    {
        var payload = new JsonObject
        {
            ["ResolutionStatus"] = "resolved",
            ["QobuzId"] = "123",
            ["MatrixOutcomes"] = new JsonArray(new JsonObject { ["Platform"] = "qobuz", ["Status"] = "resolved" })
        };

        Assert.Null(QueuePreResolutionPayload.ReadPreparationStage(payload));
        Assert.Single(QueuePreResolutionPayload.ReadMatrixOutcomes(payload));
        Assert.Equal("123", payload["QobuzId"]?.ToString());
    }

    [Fact]
    public void DeezerProcessor_MappedSeedAcquiresMappedTrackButAppliesRequestedMetadata()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var source = File.ReadAllText(Path.Join(root, "DeezSpoTag.Services/Download/Deezer/DeezerEngineProcessor.cs"));
        var buildTrack = source.IndexOf("private async Task<CoreTrack?> BuildTrackAsync", StringComparison.Ordinal);
        Assert.True(buildTrack >= 0);
        var segment = source[buildTrack..Math.Min(source.Length, buildTrack + 2200)];
        Assert.Contains("ResolveAudioAcquisitionId(EngineName, payload.DeezerId)", segment, StringComparison.Ordinal);
        Assert.Contains("HasFallbackSeedMappedAudioFor(EngineName)", segment, StringComparison.Ordinal);
        Assert.Contains("ApplyPayloadMetadataOverrides(track, payload)", segment, StringComparison.Ordinal);
    }

}
