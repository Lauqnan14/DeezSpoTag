using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Controllers.Api;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class RecommendationImplementationContractTest
{
    [Fact]
    public async Task RejectRecommendation_ReturnsBadRequest_WhenTrackSourceIdIsNotNumeric()
    {
        var controller = new LibraryRecommendationsApiController(recommendationService: null!);

        var result = await controller.RejectRecommendation(
            new LibraryRecommendationsApiController.RecommendationRejectRequest(
                LibraryId: 1,
                FolderId: null,
                StationId: "daily-rotation:l1:f1",
                TrackSourceId: "not-a-deezer-track-id",
                Isrc: null,
                Title: null,
                Artist: null),
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("trackSourceId must be a numeric Deezer track id.", badRequest.Value);
    }

    [Fact]
    public void StationsEndpoint_ReadsSavedSummariesWithoutQueueing()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "public async Task<IReadOnlyList<RecommendationStationDto>> GetStationsAsync",
            "public async Task<RecommendationDetailDto?> GetRecommendationsAsync");

        Assert.DoesNotContain("GetRecommendationsAsync(", method, StringComparison.Ordinal);
        Assert.Contains("GetSavedDailyResponseAsync(", method, StringComparison.Ordinal);
        Assert.DoesNotContain("PrepareWeeklyRecommendationsAsync(", method, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateMissingDailyPoolResponseAsync(", method, StringComparison.Ordinal);
        Assert.Contains("stations.Add(detail.Station)", method, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectRecommendation_ResolvesCanonicalScopeBeforeWritingRejection()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "public async Task<RecommendationDetailDto?> RejectRecommendationTrackAsync",
            "private async Task<RecommendationBuildResult> BuildDailyPoolAsync");

        var resolveIndex = method.IndexOf("ResolveScope(", StringComparison.Ordinal);
        var writeIndex = method.IndexOf("AddRecommendationRejectionAsync", StringComparison.Ordinal);

        Assert.True(resolveIndex >= 0, "RejectRecommendationTrackAsync must resolve a canonical recommendation scope.");
        Assert.True(writeIndex > resolveIndex, "Recommendation rejection must be written only after scope resolution.");
        Assert.Contains("scope.LibraryId", method, StringComparison.Ordinal);
        Assert.Contains("scope.FolderId", method, StringComparison.Ordinal);
        Assert.Contains("scope.StationId", method, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectRecommendation_DefersProviderRefillToPersistedGenerationState()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "public async Task<RecommendationDetailDto?> RejectRecommendationTrackAsync",
            "private async Task<List<(RecommendationScope Scope");

        // The refill request is committed atomically with the rejection in the repository;
        // the HTTP-facing service never runs provider generation itself.
        Assert.Contains("ApplyDailyRecommendationRejectionAsync", method, StringComparison.Ordinal);
        Assert.Contains("QueueReplacement:", method, StringComparison.Ordinal);
        Assert.Contains("GenerationReasonManualReplacement", method, StringComparison.Ordinal);
        Assert.DoesNotContain("await RunDailyRecommendationGenerationAsync", method, StringComparison.Ordinal);
        Assert.DoesNotContain("GetOrderedRecommendationSeedsAsync", method, StringComparison.Ordinal);
        var repository = File.ReadAllText(Path.Join(
            FindRepoRoot(), "DeezSpoTag.Services", "Library", "LibraryRepository.cs"));
        var apply = ExtractBetween(repository,
            "public async Task ApplyDailyRecommendationRejectionAsync",
            "public async Task<HashSet<string>> GetRecommendationRejectedTrackIdsAsync");
        Assert.Contains("BeginTransactionAsync", apply, StringComparison.Ordinal);
        Assert.Contains("CommitAsync", apply, StringComparison.Ordinal);
        Assert.DoesNotContain("catch", apply, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedRecommendationRebuild_PreservesLastSavedDailyPool()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "public async Task<RecommendationDetailDto?> RebuildRecommendationsAsync",
            "public async Task<RecommendationDetailDto?> RejectRecommendationTrackAsync");
        var coordinator = ExtractBetween(
            source,
            "private async Task<bool> RunDailyRecommendationGenerationAsync",
            "private async Task FailRecommendationGenerationAsync");

        Assert.Contains("_dailyPoolCache.TryRemove(cacheKey, out _)", method, StringComparison.Ordinal);
        Assert.Contains("RunDailyRecommendationGenerationAsync", method, StringComparison.Ordinal);
        Assert.Contains("forceReset: true", method, StringComparison.Ordinal);
        Assert.DoesNotContain("DeletePlaylistTrackCandidateCacheAsync", coordinator, StringComparison.Ordinal);
        Assert.Contains("PersistDailyPoolAsync", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public void RefreshDailyRecommendationFolder_DoesNotAbortRunOnNonShutdownTimeout()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "private async Task RefreshDailyRecommendationFolderAsync",
            "private async Task RefreshDailyRecommendationScopeAsync");

        Assert.Contains("catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)", method, StringComparison.Ordinal);
        Assert.Contains("Daily recommendation refresh timed out", method, StringComparison.Ordinal);
    }

    [Fact]
    public void RecommendationGeneration_UsesPersistentStateAndNoInMemoryBuildAuthority()
    {
        var source = ReadRecommendationServiceSource();

        Assert.Contains("RequestRecommendationGenerationAsync", source, StringComparison.Ordinal);
        Assert.Contains("TryStartRecommendationGenerationAsync", source, StringComparison.Ordinal);
        Assert.Contains("TryStartRecommendationGenerationAttemptAsync", source, StringComparison.Ordinal);
        Assert.Contains("CompleteRecommendationGenerationAttemptAsync", source, StringComparison.Ordinal);
        Assert.Contains("FailRecommendationGenerationAttemptAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_backgroundDailyPoolBuilds", source, StringComparison.Ordinal);
        Assert.DoesNotContain("_dailyPoolBuildFailures", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TryEnterDailyPoolBuild", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordDailyPoolBuildFailure", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RecommendationAutomation_RunsPublicationClockAndPreparationSchedule()
    {
        var source = File.ReadAllText(Path.Join(
            FindRepoRoot(),
            "DeezSpoTag.Web",
            "Services",
            "LibraryRecommendationAutomationHostedService.cs"));

        Assert.Contains("_recommendationService.ReconcileRecommendationGenerationAsync(", source, StringComparison.Ordinal);
        Assert.Contains("RunHeavyWorkAsync", source, StringComparison.Ordinal);
        Assert.Contains("ActivateReadyDailyRecommendationsAsync", source, StringComparison.Ordinal);
        Assert.Contains("PublicationClockAsync", source, StringComparison.Ordinal);
        Assert.Contains("IsDailyPreparationDueAsync", source, StringComparison.Ordinal);
        Assert.Contains("PreparePendingDailyRecommendationsAsync", source, StringComparison.Ordinal);
        Assert.Contains("HasDueManualDailyReplacementAsync", source, StringComparison.Ordinal);
        Assert.Contains("ProcessDueManualDailyReplacementsAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("RunRecommendationLoopsAsync", source, StringComparison.Ordinal);
        // Publication must never wait for the heavy work gate.
        var clock = ExtractBetween(source, "private async Task PublicationClockAsync", "private static TimeSpan GetReconciliationDelay");
        Assert.DoesNotContain("RunHeavyWorkAsync", clock, StringComparison.Ordinal);
    }

    [Fact]
    public void DailyReadsAreFrozenWithoutReselectionOrWrites()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "private async Task<RecommendationDetailDto> GetCurrentDailyResponseAsync",
            "private const string FolderContentMusic");

        Assert.DoesNotContain("GetRecommendationRejectedTrackIdsAsync", method, StringComparison.Ordinal);
        Assert.DoesNotContain("GetPlaylistWatchIgnoredTrackIdsAsync", method, StringComparison.Ordinal);
        Assert.DoesNotContain("EvaluateDailyAiPolicy", method, StringComparison.Ordinal);
        Assert.DoesNotContain("BuildVisibleDailySelection", method, StringComparison.Ordinal);
        Assert.DoesNotContain("UpsertPlaylistTrackCandidateCacheAsync", method, StringComparison.Ordinal);
        Assert.DoesNotContain("PublishRecommendationSnapshotAsync", method, StringComparison.Ordinal);
        // Stored published order is served directly; only legacy full-pool rows project deterministically.
        Assert.Contains("BuildSavedDailySelection", method, StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticScheduleStagesPreparedSelectionsAndRemovedDailyMaintenance()
    {
        var source = ReadRecommendationServiceSource();

        Assert.Contains("StagePreparedDailyRecommendationSnapshotAsync", source, StringComparison.Ordinal);
        Assert.Contains("ActivatePreparedDailyRecommendationSnapshotsAsync", source, StringComparison.Ordinal);
        Assert.Contains("PreparedDailyPoolCacheSource", source, StringComparison.Ordinal);
        var reconcile = ExtractBetween(
            source,
            "public async Task ReconcileRecommendationGenerationAsync",
            "private async Task InitializeMissingWeeklyRecommendationsAsync");
        Assert.DoesNotContain("RefreshDailyRecommendationsForDateAsync(today,", reconcile, StringComparison.Ordinal);
        var maintenance = ExtractBetween(
            source,
            "private async Task MaintainSavedRecommendationsAsync",
            "private async Task RunRecommendationMaintenanceAsync");
        Assert.DoesNotContain("DailyPoolCacheSource", maintenance, StringComparison.Ordinal);
        Assert.DoesNotContain("EnrichRecommendationMetadataAsync", maintenance, StringComparison.Ordinal);
    }

    [Fact]
    public void ShazamRecommendationResolution_UsesCentralResolverWithoutLooseFallbacks()
    {
        var source = ReadRecommendationServiceSource();
        var method = ExtractBetween(
            source,
            "private async Task<string> ResolveDeezerIdAsync",
            "private async Task<string> TryResolveShazamCardThroughCentralResolverAsync");

        var centralIndex = method.IndexOf("TryResolveShazamCardThroughCentralResolverAsync", StringComparison.Ordinal);

        Assert.True(centralIndex >= 0, "Shazam recommendation related cards must use central identity resolution.");
        Assert.DoesNotContain("TryResolveShazamCardByIsrcAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TryResolveShazamCardByMetadataAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public void RecommendationGeneration_RecordsExposureHistoryForRotation()
    {
        var source = ReadRecommendationServiceSource();

        Assert.Contains("ExposureHistoryCacheSource", source, StringComparison.Ordinal);
        Assert.Contains("PreferFreshRecommendationCandidatesAsync", source, StringComparison.Ordinal);
        Assert.Contains("PersistRecommendationExposureHistoryAsync", source, StringComparison.Ordinal);
    }

    private static string ReadRecommendationServiceSource()
        => File.ReadAllText(Path.Join(FindRepoRoot(), "DeezSpoTag.Web", "Services", "LibraryRecommendationService.cs"));

    private static string ExtractBetween(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidOperationException($"{startMarker} was not found.");
        }

        var end = source.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException($"{endMarker} was not found.");
        }

        return source[start..end];
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "DeezSpoTag.Web")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName ?? string.Empty;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
