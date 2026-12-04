using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     Guardrails for the pre-tag album-organization boundary.
/// </summary>
/// <remarks>
///     <para>
///         For an external-file operation a verified release is selected after provider matching.
///         That match is the point at which the whole album must be organized, before a single tag is
///         written, so every track of one release lands in one staging folder.
///     </para>
///     <para>
///         The previous behaviour materialized each file immediately before its own tag write, so track 1 was
///         moved and tagged while track 2 was still being identified - and track 2 could resolve to a
///         different folder. An album would arrive split across two directories, each with a partial set of
///         tags, which is precisely the state the folder-uniformity rules exist to prevent.
///     </para>
/// </remarks>
public sealed class PreTagAlbumOrganizationBoundaryTest
{
    [Theory]
    [InlineData("compatible")]
    [InlineData("persistent-conflict")]
    [InlineData("transient-conflict")]
    [InlineData("metadata-variation")]
    [InlineData("disagreeing-conflicts")]
    [InlineData("isrc-only")]
    [InlineData("alternate-version")]
    [InlineData("aye")]
    [InlineData("llcoolj")]
    public async System.Threading.Tasks.Task FortyFiveExternalFilesAreResolvedInProviderOrderAndReusedWithoutAnotherLookup(string scenario)
    {
        var root = Path.Join(Path.GetTempPath(), "external-enrichment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var shazamEnv = new ShazamEnvironmentFixture();
        try
        {
            WriteRecognitionScript(shazamEnv, scenario);
            using var shazam = CreateShazamService(shazamEnv);
            var files = new List<string>();
            var recognition = new Dictionary<string, ShazamRecognitionInfo?>(StringComparer.OrdinalIgnoreCase);
            for (var n = 1; n <= 45; n++)
            {
                var path = Path.Join(root, $"Song Number {n:D2}.wav");
                DeliveredAudioQualityGuardTest.WriteWave(path, 16);
                using (var audio = TagLib.File.Create(path))
                {
                    var special = n == 1;
                    audio.Tag.Title = special && scenario == "aye" ? "Aye [Explicit]"
                        : special && scenario == "llcoolj" ? "Mama Said Knock You Out"
                        : $"Song Number {n:D2}";
                    audio.Tag.Performers = special && scenario == "aye"
                        ? new[] { "Lil Uzi Vert", "Travis Scott" }
                        : special && scenario == "llcoolj" ? new[] { "LL COOL J" }
                        : new[] { "Test Performer" };
                    audio.Tag.AlbumArtists = audio.Tag.Performers;
                    audio.Tag.Album = special && scenario == "llcoolj"
                        ? "Austin City Limits - Live" : "Original Album";
                    if (special && scenario is "aye" or "llcoolj" or "isrc-only")
                    {
                        audio.Tag.ISRC = scenario == "aye" ? "USAT22306849"
                            : scenario == "llcoolj" ? "FR5R00907805" : "USAAA2600001";
                    }
                    audio.Save();
                }
                files.Add(path);
            }
            // A conflicting cached answer is not corroboration: the production guard must
            // discard it and re-run the bounded recognition sequence before deciding.
            if (scenario is "persistent-conflict" or "transient-conflict")
                recognition[files[0]] = new() { Title = "Completely Different Recording", Artist = "Another Performer" };

            var conflicting = scenario == "persistent-conflict";
            var expectedCount = conflicting || scenario is "aye" or "llcoolj" ? 44 : 45;
            var calls = new List<string>();
            using var http = new System.Net.Http.HttpClient(new ExternalCatalogHandler(calls));
            var apple = new ItunesClient(http, NullLogger<ItunesClient>.Instance);
            apple.SetRateLimit(int.MaxValue);
            var deezer = new DeezerClient(http, NullLogger<DeezerClient>.Instance);
            var runner = (LocalAutoTagRunner)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LocalAutoTagRunner));
            void Field(string name, object value) => typeof(LocalAutoTagRunner).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(runner, value);
            Field("_logger", NullLogger<LocalAutoTagRunner>.Instance);
            Field("_itunesMatcher", new ItunesMatcher(apple));
            Field("_deezerMatcher", new DeezerMatcher(deezer, NullLogger<DeezerMatcher>.Instance));
            Field("_shazamRecognitionService", shazam);
            var config = new LocalAutoTagRunner.AutoTagRunnerConfig
            {
                ManualReleasePreference = "single", ManualDestinationFolderId = 7, MaterializeToTemplatePath = true,
                Platforms = new() { "itunes", "deezer" }, Tags = new() { "title", "artist", "album" },
                Custom = System.Text.Json.Nodes.JsonNode.Parse("{\"shazam\":{\"min_artist_similarity\":100}}")!.AsObject()
            };
            var planType = typeof(LocalAutoTagRunner).GetNestedType("AutoTagRunPlan", BindingFlags.NonPublic)!;
            var plan = Activator.CreateInstance(planType, nonPublic: true)!;
            void Set(string name, object value) => planType.GetProperty(name)!.SetValue(plan, value);
            var settings = new DeezSpoTag.Core.Models.Settings.DeezSpoTagSettings { DownloadLocation = root };
            Set("JobId", "test"); Set("ConfigPath", Path.Join(root, "runtime.json")); Set("Config", config);
            Set("TargetPath", root); Set("Settings", settings); Set("TagSettings", new DeezSpoTag.Core.Models.Settings.TagSettings());
            Set("Files", files); Set("ShazamCache", recognition); Set("ForceShazamMatch", true); Set("EnableShazamFallback", true);
            Set("EffectivePlatforms", new List<string> { "itunes", "deezer" });
            Set("MatchingConfig", new AutoTagMatchingConfig { PreferredReleaseType = "single", PreferAvailableRelease = true });
            Set("PlatformSupportedTags", Activator.CreateInstance(planType.GetProperty("PlatformSupportedTags")!.PropertyType)!);
            var cacheType = typeof(LocalAutoTagRunner).GetNestedType("JobMatchCacheState", BindingFlags.NonPublic)!;
            var cache = Activator.CreateInstance(cacheType, nonPublic: true)!;
            var statuses = new List<DeezSpoTag.Web.Services.TaggingStatusWrap>();
            var logs = new List<string>();
            var prepare = typeof(LocalAutoTagRunner).GetMethod("PrepareExternalFileEnrichmentAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (System.Threading.Tasks.Task)prepare.Invoke(runner, new object[] { plan, cache,
                new Action<DeezSpoTag.Web.Services.TaggingStatusWrap>(statuses.Add), new Action<string>(logs.Add), default(System.Threading.CancellationToken) })!;

            var providerCount = conflicting ? 44 : 45;
            Assert.Equal(providerCount, logs.Count(line => line.Contains("itunes match starting", StringComparison.Ordinal)));
            Assert.Equal(providerCount, logs.Count(line => line.Contains("deezer match starting", StringComparison.Ordinal)));
            Assert.True(calls.FindLastIndex(call => call.StartsWith("itunes:", StringComparison.Ordinal))
                < calls.FindIndex(call => call.StartsWith("deezer:", StringComparison.Ordinal)));
            var rejectedCandidate = scenario is "disagreeing-conflicts" or "isrc-only" or "alternate-version" or "llcoolj";
            Assert.Equal(providerCount - (rejectedCandidate ? 1 : 0), statuses.Count(status => status.Status?.Outcome == "fingerprint_identified"));
            Assert.Equal(conflicting ? 1 : 0, statuses.Count(status => status.Status?.Outcome == "fingerprint_conflict"));

            if (scenario is "isrc-only" or "alternate-version" or "aye" or "llcoolj")
            {
                using var physical = TagLib.File.Create(files[0]);
                var expectedTitle = scenario == "aye" ? "Aye [Explicit]"
                    : scenario == "llcoolj" ? "Mama Said Knock You Out" : "Song Number 01";
                var expectedIsrc = scenario == "aye" ? "USAT22306849"
                    : scenario == "llcoolj" ? "FR5R00907805"
                    : scenario == "isrc-only" ? "USAAA2600001" : null;
                Assert.Equal(expectedTitle, physical.Tag.Title);
                Assert.Equal(expectedIsrc, physical.Tag.ISRC);
                if (scenario == "llcoolj") Assert.Equal("Austin City Limits - Live", physical.Tag.Album);
                if (scenario == "aye")
                {
                    Assert.Contains("Lil Uzi Vert", physical.Tag.Performers);
                    Assert.Contains("Travis Scott", physical.Tag.Performers);
                }
            }

            var reviewed = (System.Collections.Generic.ISet<string>)planType.GetProperty("ReviewedFiles")!.GetValue(plan)!;
            if (conflicting)
            {
                Assert.Contains(files[0], reviewed);
                var resolved = (System.Collections.IDictionary)planType.GetProperty("ResolvedManualInfo")!.GetValue(plan)!;
                Assert.False(resolved.Contains(files[0]));
            }
            else
            {
                Assert.Empty(reviewed);
            }

            var frozen = (System.Collections.IDictionary)planType.GetProperty("FrozenManualReleases")!.GetValue(plan)!;
            Assert.True(frozen.Count == expectedCount, $"Expected {expectedCount} frozen releases, got {frozen.Count}.\n" + string.Join("\n", logs));
            for (var index = conflicting ? 1 : 0; index < 45; index++)
            {
                var release = frozen[index];
                if (release is null) continue; // the special first file has no catalog release in this fixture
                Assert.Equal(index < 15 ? "album" : "single", release.GetType().GetProperty("ReleaseType")!.GetValue(release));
                Assert.Equal(index < 15 ? "Verified Album" : $"Single {index + 1:D2}", release.GetType().GetProperty("Album")!.GetValue(release));
            }

            var recognitionsBefore = RecognitionCount(shazamEnv);
            Assert.True(recognitionsBefore >= expectedCount * 2, "Synthetic recognition must actually run for the files that were not cached.");
            var lookupCount = calls.Count;
            await (System.Threading.Tasks.Task)prepare.Invoke(runner, new object[] { plan, cache,
                new Action<DeezSpoTag.Web.Services.TaggingStatusWrap>(statuses.Add), new Action<string>(logs.Add), default(System.Threading.CancellationToken) })!;
            Assert.Equal(lookupCount, calls.Count);
            Assert.Equal(recognitionsBefore, RecognitionCount(shazamEnv));

            using var unchanged = TagLib.File.Create(files[0]);
            Assert.Equal(scenario == "llcoolj" ? "Austin City Limits - Live" : "Original Album", unchanged.Tag.Album);
            Assert.Equal(scenario == "aye" ? "Aye [Explicit]"
                : scenario == "llcoolj" ? "Mama Said Knock You Out" : "Song Number 01", unchanged.Tag.Title);
            Assert.Equal(scenario == "aye" ? new[] { "Lil Uzi Vert", "Travis Scott" }
                : scenario == "llcoolj" ? new[] { "LL COOL J" } : new[] { "Test Performer" }, unchanged.Tag.Performers);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class ExternalCatalogHandler(List<string> calls) : System.Net.Http.HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var apple = uri.Host == "itunes.apple.com";
            calls.Add((apple ? "itunes:" : "deezer:") + uri.PathAndQuery);
            var decoded = Uri.UnescapeDataString(uri.Query).Replace('+', ' ');
            var number = System.Text.RegularExpressions.Regex.Match(decoded, "Song Number (\\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var n = number.Success ? int.Parse(number.Groups[1].Value) : int.TryParse(uri.Segments.Last(), out var id) ? id - 1000 : 1;
            object payload;
            if (apple)
            {
                object Track(bool single) => new { wrapperType = "track", kind = "song", artistName = "Test Performer",
                    trackName = $"Song Number {n:D2}", trackId = 1000 + n, collectionId = single ? 300 : 200,
                    collectionName = single ? $"Single {n:D2}" : "Verified Album", trackCount = single ? 1 : 45,
                    trackNumber = single ? 1 : n, trackTimeMillis = 1000 };
                payload = new { results = n <= 15 ? new[] { Track(false) } : n <= 30 ? new[] { Track(true) } : new[] { Track(false), Track(true) } };
            }
            else if (uri.AbsolutePath.StartsWith("/album/", StringComparison.Ordinal))
                payload = new { id = 200, title = "Verified Album", record_type = "album", nb_tracks = 45,
                    artist = new { id = 1, name = "Test Performer" }, contributors = Array.Empty<object>(), genres = new { data = Array.Empty<object>() } };
            else
            {
                var track = new { id = 1000 + n, title = $"Song Number {n:D2}", duration = 1,
                    artist = new { id = 1, name = "Test Performer" }, album = new { id = 200, title = "Verified Album" },
                    track_position = n, disk_number = 1 };
                payload = uri.AbsolutePath.StartsWith("/search/", StringComparison.Ordinal) ? new { data = new[] { track } } : (object)track;
            }
            return System.Threading.Tasks.Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent(System.Text.Json.JsonSerializer.Serialize(payload))
            });
        }
    }

    // ─────────────────────────── Shazam is a recognizer, not a gate ───────────────────────────

    /// <summary>
    ///     A Shazam miss must let the rest of the chain run.
    /// </summary>
    /// <remarks>
    ///     The old branch sent the file straight to review and returned, so MusicBrainz and every later
    ///     platform were never consulted. For a track a recognizer could not hear but a catalogue could
    ///     identify, that produced a review card instead of a tagged file - and the resulting review was
    ///     indistinguishable from a file no platform could identify at all.
    /// </remarks>
    [Fact]
    public void AShazamNoMatchNoLongerSendsTheFileToReviewOnItsOwn()
    {
        var source = ReadRunner("LocalAutoTagRunner.RunOrchestration.cs");

        Assert.DoesNotContain(
            "\"Shazam could not identify the staged audio file.\"",
            source,
            StringComparison.Ordinal);

        // The remaining branch already continued the chain; the manual-only twin that returned early is gone.
        Assert.DoesNotContain(
            "isManualEnrichment && shazamResult.FailureKind == ShazamFailureKind.NoMatch",
            source,
            StringComparison.Ordinal);

        Assert.Contains(
            "shazamResult.FailureKind == ShazamFailureKind.NoMatch",
            source,
            StringComparison.Ordinal);
    }

    /// <summary>
    ///     Review is still reachable, and only when the whole enabled chain failed.
    /// </summary>
    [Fact]
    public void ReviewSurvivesWhenTheWholeChainYieldsNoIdentity()
    {
        var source = ReadRunner("LocalAutoTagRunner.RunOrchestration.cs");
        var emitting = ReadRunner("LocalAutoTagRunner.StatusEmitting.cs");

        Assert.Contains("EmitReviewStatus(", source, StringComparison.Ordinal);
        Assert.Contains("ReviewedFiles.Add(", source, StringComparison.Ordinal);

        // The last-platform rejection helper still ends in review rather than a silent skip.
        Assert.Contains(
            "if (IsLastPlatform(context) && !WasTaggedByAnyPlatform(context))",
            emitting,
            StringComparison.Ordinal);
    }

    // ─────────────────────────── the boundary itself ───────────────────────────

    /// <summary>
    ///     Only external-file operations organize before tagging.
    /// </summary>
    /// <remarks>
    ///     An ordinary library enrichment run must not reorganize the library root as a side effect of being
    ///     tagged, and download_enrichment leaves its move to orchestration. Both keep the existing per-file
    ///     behaviour exactly.
    /// </remarks>
    [Theory]
    [InlineData("album", 7L, true)]
    [InlineData("single", 1L, true)]
    [InlineData("album", null, false)]
    [InlineData(null, 7L, false)]
    [InlineData(null, null, false)]
    [InlineData("", 7L, false)]
    [InlineData("album", 0L, false)]
    public void ThePrePassIsGatedOnTheExternalFileOperationShape(
        string? releasePreference,
        long? destinationFolderId,
        bool expected)
        => Assert.Equal(expected, IsExternalFileOrganizationRun(releasePreference, destinationFolderId));

    /// <summary>
    ///     The organization pass must run for the whole batch before the platform loop starts.
    /// </summary>
    /// <remarks>
    ///     This is the whole point of the change. A pre-pass invoked per (file, platform) would still tag
    ///     track 1 before track 2 was identified, which is the defect being fixed. The ordering assertion is
    ///     the only thing that distinguishes a real boundary from a helper called in the wrong place.
    /// </remarks>
    [Fact]
    public void OrganizationRunsForTheWholeBatchBeforeThePlatformLoopStarts()
    {
        var source = ReadRunner("LocalAutoTagRunner.RunOrchestration.cs");

        var passIndex = source.IndexOf("ExecuteLibraryWideEnhancementBatchesAsync", StringComparison.Ordinal);
        Assert.True(passIndex > 0, "The library-wide pass was not found.");

        var organizeIndex = source.IndexOf("OrganizeExternalFileBatchBeforeTagging", passIndex, StringComparison.Ordinal);
        var platformLoopIndex = source.IndexOf(
            "for (var platformIndex = firstPlatformIndex; platformIndex < plan.PlatformCount; platformIndex++)",
            passIndex,
            StringComparison.Ordinal);

        Assert.True(organizeIndex > 0, "The pre-tag organization pass was not found inside the library-wide pass.");
        Assert.True(
            platformLoopIndex > organizeIndex,
            "The organization pass must be invoked before the platform loop begins, or track 1 is still tagged "
            + "before track 2 has been identified.");

        // It has to sit inside the batch loop too: albums are organized as complete groups.
        var batchLoopIndex = source.IndexOf(
            "for (var rangeIndex = resumeRangeIndex; rangeIndex < ranges.Count; rangeIndex++)",
            passIndex,
            StringComparison.Ordinal);
        Assert.True(batchLoopIndex > 0 && organizeIndex > batchLoopIndex);
    }

    /// <summary>
    ///     The tagging pass must reuse the pre-organized path instead of moving the file again.
    /// </summary>
    [Fact]
    public void LaterPlatformsReuseThePreOrganizationPath()
    {
        var apply = ReadRunner("LocalAutoTagRunner.PlatformMatching.cs");
        var start = apply.IndexOf("private async Task ApplyResolvedMatchAsync", StringComparison.Ordinal);
        Assert.True(start > 0);
        var method = apply[start..];

        // This is what makes the reuse work: a file the pre-pass already organized must not be materialized
        // a second time when its own tagging platform runs.
        Assert.Contains(
            "context.Plan.MaterializedManualPaths.TryGetValue(context.FileIndex, out var materializedPath)",
            method,
            StringComparison.Ordinal);

        // And the plan is rewritten in place, so every later platform sees the new location.
        Assert.Contains("context.Plan.Files[context.FileIndex] = context.File", method, StringComparison.Ordinal);
    }

    // ─────────────────────────── real album-uniformity behaviour ───────────────────────────

    /// <summary>
    ///     Every track of one recognized album resolves to a single shared staging root.
    /// </summary>
    /// <remarks>
    ///     The album case the boundary exists for, against real directories rather than a source string: two
    ///     tracks of one release and one of another must be handed the root of their own album, so both
    ///     tracks of the first land in one folder and the third does not join them.
    /// </remarks>
    [Fact]
    public void EveryTrackOfOneAlbumResolvesToASingleSharedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dst-pretag-{Guid.NewGuid():N}");
        var albumA = Path.Combine(root, "Boards of Canada", "Music Has the Right to Children");
        var albumB = Path.Combine(root, "Boards of Canada", "Geogaddi");
        try
        {
            Directory.CreateDirectory(albumA);
            Directory.CreateDirectory(albumB);

            // Two tracks of one release, plus one of a different release.
            var oneAlbum = new List<string?> { albumA, albumA };
            var other = new List<string?> { albumB };

            var sharedForOneAlbum = ResolveSharedAlbumRoot(oneAlbum);
            var sharedForOther = ResolveSharedAlbumRoot(other);

            Assert.Equal(Normalize(albumA), Normalize(sharedForOneAlbum!));
            Assert.Equal(Normalize(albumB), Normalize(sharedForOther!));

            // The decisive assertion: two tracks of one album get the SAME root, and a different album does not.
            Assert.NotEqual(Normalize(sharedForOneAlbum!), Normalize(sharedForOther!));
        }
        finally
        {
            TryDelete(root);
        }
    }

    /// <summary>
    ///     A group whose members disagree about their root resolves to the first established one, not to
    ///     whichever member happens to be processed last.
    /// </summary>
    [Fact]
    public void ADisagreeingGroupResolvesToTheFirstEstablishedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dst-pretag-disagree-{Guid.NewGuid():N}");
        try
        {
            var first = Path.Combine(root, "first");
            var second = Path.Combine(root, "second");
            Directory.CreateDirectory(first);
            Directory.CreateDirectory(second);

            var resolved = ResolveSharedAlbumRoot([first, second]);

            // First-wins keeps the whole group in one place; picking arbitrarily would split the album again.
            Assert.Equal(Normalize(first), Normalize(resolved!));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void AGroupWithNoEstablishedRootFallsBackToTheSuppliedRoot()
    {
        var fallback = Path.Combine(Path.GetTempPath(), "dst-pretag-fallback");
        var resolved = ResolveSharedAlbumRoot([null, null], fallback);

        Assert.NotNull(resolved);
        Assert.Equal(Normalize(fallback), Normalize(resolved!));
    }

    [Fact]
    public void AnEmptyGroupResolvesToNothing()
        => Assert.Null(ResolveSharedAlbumRoot([]));

    /// <summary>
    ///     A file already sitting at its organized path is not treated as a different file.
    /// </summary>
    /// <remarks>
    ///     The pre-pass rewrites the runtime config's target paths as it organizes, so after a restart the
    ///     plan already points at the organized location and re-running organization must be inert. This is
    ///     what makes the "interrupted after organization" resume case safe.
    /// </remarks>
    [Fact]
    public void AnAlreadyOrganizedPathIsRecognisedAsTheSameFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dst-pretag-idem-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            var organized = Path.Combine(root, "Boards of Canada", "Roygbiv", "01 Track.flac");
            var elsewhere = Path.Combine(root, "staging", "01 Track.flac");
            Directory.CreateDirectory(Path.GetDirectoryName(organized)!);
            Directory.CreateDirectory(Path.GetDirectoryName(elsewhere)!);
            File.WriteAllText(organized, "audio");

            Assert.True(PathsReferToSameFile(organized, organized));
            Assert.False(PathsReferToSameFile(organized, elsewhere));
        }
        finally
        {
            TryDelete(root);
        }
    }

    /// <summary>
    ///     A collision with an unrelated file must not overwrite it.
    /// </summary>
    /// <remarks>
    ///     Two different releases can legitimately resolve to the same filename. Overwriting the other file
    ///     would destroy a track the reader already has.
    /// </remarks>
    [Fact]
    public void ACollisionAllocatesANewNameInsteadOfOverwriting()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dst-pretag-collide-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(root);
            var destination = Path.Combine(root, "01 Track.flac");
            File.WriteAllText(destination, "someone else's audio");

            var source = Path.Combine(root, "mine.flac");
            File.WriteAllText(source, "mine");

            var method = typeof(LocalAutoTagRunner).GetMethod(
                "ResolveTemplateMaterializationDestination",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            var settings = new Core.Models.Settings.DeezSpoTagSettings();

            var resolved = (string)method.Invoke(null, [source, destination, settings])!;

            Assert.NotEqual(Normalize(destination), Normalize(resolved));
            Assert.Equal("someone else's audio", File.ReadAllText(destination));
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ─────────────────────────── helpers ───────────────────────────

    /// <summary>
    /// A real recognition service driven by a deterministic ported-recognizer stand-in.
    /// The recognizer returns the embedded identity for every file; only the persistent
    /// conflict scenario keeps a different identity on both signature windows so the
    /// production conflict safeguard is exercised rather than bypassed.
    /// </summary>
    private static void WriteRecognitionScript(ShazamEnvironmentFixture environment, string scenario)
    {
        var script = Path.Join(environment.ContentRootPath, "Tools", "shazam_port", "recognize.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, """
            import json,sys,pathlib,re
            window=int(sys.argv[sys.argv.index('--signature-seconds')+1]) if '--signature-seconds' in sys.argv else 12
            name=pathlib.Path(sys.argv[1]).name
            with open(pathlib.Path(sys.argv[0]).with_name('recognitions.txt'),'a') as log:
                log.write(name+'|'+str(window)+'\n')
            match=re.search(r'Song Number (\d+)',name)
            number=int(match.group(1)) if match else 1
            scenario='__SCENARIO__'
            if scenario=='persistent-conflict' and number==1:
                track='conflict'; title='Completely Different Recording'; artist='Another Performer'
            elif scenario=='disagreeing-conflicts' and number==1:
                track='other-'+str(window); title='Other Recording '+str(window); artist='Another Performer'
            else:
                track=str(1000+number); title='Song Number %02d'%number; artist='Test Performer'
                if scenario=='metadata-variation' and number==1:
                    title+=' (Bonus Track)'; artist+=' & Guest'
            isrc=None
            if scenario=='isrc-only' and number==1:
                isrc='USDJ29000008'
            elif scenario=='alternate-version' and number==1:
                title='Song Number 01 (Remix)'
            elif scenario=='aye' and number==1:
                track='aye'; title='Aye (feat. Travis Scott)'; artist='Lil Uzi Vert'; isrc='USAT22306849'
            elif scenario=='llcoolj' and number==1:
                track='6021058'; title='Mama Said Knock You Out'; artist='LL COOL J'; isrc='USDJ29000008'
            print(json.dumps({'ok':True,'matched':True,'summary':{
                'trackId':track,'title':title,'artist':artist,'isrc':isrc}}))
            """.Replace("__SCENARIO__", scenario, StringComparison.Ordinal));
    }

    private static ShazamRecognitionService CreateShazamService(ShazamEnvironmentFixture environment)
        => new(environment, null!, NullLogger<ShazamRecognitionService>.Instance);

    private static int RecognitionCount(ShazamEnvironmentFixture environment)
    {
        var log = Path.Join(environment.ContentRootPath, "Tools", "shazam_port", "recognitions.txt");
        return File.Exists(log) ? File.ReadAllLines(log).Length : 0;
    }

    private sealed class ShazamEnvironmentFixture : IWebHostEnvironment, IDisposable
    {
        public string ContentRootPath { get; set; } =
            Path.Join(Path.GetTempPath(), "pretag-shazam-" + Guid.NewGuid().ToString("N"));
        public string WebRootPath { get; set; } = "";
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Development";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public void Dispose()
        {
            if (Directory.Exists(ContentRootPath)) Directory.Delete(ContentRootPath, true);
        }
    }

    private static bool IsExternalFileOrganizationRun(string? releasePreference, long? destinationFolderId)
    {
        var method = typeof(LocalAutoTagRunner).GetMethod(
            "IsExternalFileOrganizationRun",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        return (bool)method.Invoke(null, [releasePreference, destinationFolderId])!;
    }

    private static string? ResolveSharedAlbumRoot(IReadOnlyList<string?> albumRoots, string? fallback = null)
    {
        var method = typeof(LocalAutoTagRunner).GetMethod(
            "ResolveSharedAlbumRoot",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        return (string?)method.Invoke(null, [albumRoots, fallback]);
    }

    private static bool PathsReferToSameFile(string left, string right)
    {
        var method = typeof(LocalAutoTagRunner).GetMethod(
            "PathsReferToSameFile",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        return (bool)method.Invoke(null, [left, right])!;
    }

    private static string Normalize(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
        catch (IOException)
        {
            // A leftover temp directory is not a test failure.
        }
    }

    private static string ReadRunner(string fileName)
        => File.ReadAllText(Path.Join(ResolveRepoRoot(), "DeezSpoTag.Web", "Services", "AutoTag", fileName));

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (Directory.Exists(Path.Join(current.FullName, "DeezSpoTag.Web"))
                && Directory.Exists(Path.Join(current.FullName, "DeezSpoTag.Services")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
