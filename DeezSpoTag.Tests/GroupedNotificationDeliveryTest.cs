using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// End-to-end coverage for grouped outbound summaries: producers -> durable jobs -> entries ->
/// outbox -> OpenWA payloads. No real message is sent; all transports are fakes.
/// </summary>
public sealed class GroupedNotificationDeliveryTest : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "grouped-notifications-" + Guid.NewGuid().ToString("N"));
    private readonly NotificationStore _store;
    private readonly RecordingHandler _http = new();

    public GroupedNotificationDeliveryTest()
    {
        Directory.CreateDirectory(_root);
        _store = new NotificationStore(new StubEnvironment(_root), NullLogger<NotificationStore>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task DownloadFailuresProduceOneOutboundSummaryAndKeepIndividualSidebarRecords()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "https://notify.example.test/outbox";
        preferences.OpenWaBaseUrl = "https://openwa.example.test";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.DownloadFailed].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.DownloadFailed,
                "One Dance", "Queued uuid one")
            {
                DedupeKey = "download_failed:uuid-one",
                SuppressOutbound = true
            });
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.DownloadFailed,
                "Passionfruit", "Queued uuid two")
            {
                DedupeKey = "download_failed:uuid-two",
                SuppressOutbound = true
            });
            for (var i = 0; i < 100 && (await _store.GetAsync()).Count < 2; i++) await Task.Delay(10);

            await service.RaiseGroupedAsync(new NotificationRequest(
                NotificationKinds.DownloadFailed,
                "2 downloads failed",
                "• One Dance — not found\n• Passionfruit — source unavailable",
                NotificationSeverity.Warning,
                "download_failed:workload:run-1",
                "workload",
                "run-1"),
                ["download_failed:uuid-one", "download_failed:uuid-two"]);

            for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e =>
                     e.DedupeKey == "download_failed:workload:run-1" && e.WebhookPending); i++)
                await Task.Delay(10);

            var entries = await _store.GetAsync();
            var summary = Assert.Single(entries, e => e.DedupeKey == "download_failed:workload:run-1");
            Assert.Contains("One Dance", summary.Body);
            Assert.Contains("Passionfruit", summary.Body);
            Assert.Equal(3, entries.Count);
            var deliveries = await _store.GetDeliveryStatusAsync();
            Assert.True(deliveries.Items.Count >= 1);
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var sent = Assert.Single(_http.Bodies);
            Assert.Contains("deezspotag_download_failed", sent, StringComparison.Ordinal);
            Assert.Contains("One Dance", sent, StringComparison.Ordinal);
            Assert.Contains("Passionfruit", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("Queued uuid one", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void ProducersUseStableGroupedIdentities()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var download = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Services", "DownloadOrchestrationService.cs"));
        Assert.Contains("RaiseGroupedAsync", download, StringComparison.Ordinal);
        Assert.Contains("download_failed:workload:", download, StringComparison.Ordinal);
        var watchlist = File.ReadAllText(Path.Combine(root, "DeezSpoTag.Web", "Services", "WatchlistRunCoordinator.cs"));
        Assert.Contains("RaiseGroupedAsync", watchlist, StringComparison.Ordinal);
        Assert.Contains("run_completed:watchlist:", watchlist, StringComparison.Ordinal);
        Assert.Contains("GetRaisedKeysAsync", watchlist, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RepeatedGroupedSummaryKeepsOneDurableEntry()
    {
        using var service = NewService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            var request = new NotificationRequest(
                NotificationKinds.DownloadFailed, "1 failed", "• One — reason",
                NotificationSeverity.Warning, "download_failed:workload:same", "workload", "same");
            await service.RaiseGroupedAsync(request, []);
            await service.RaiseGroupedAsync(request, []);
            for (var i = 0; i < 100 && (await _store.GetAsync()).Count == 0; i++) await Task.Delay(10);
            await Task.Delay(300);
            Assert.Single((await _store.GetAsync()).Where(e => e.DedupeKey == "download_failed:workload:same"));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task PublicApiGroupedSummaryIsDurable()
    {
        var preferences = NotificationPreferences.CreateDefault();
        preferences.WebhookUrl = "https://notify.example.test/outbox";
        preferences.Events[NotificationKinds.ProviderUnhealthy].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService();
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseAsync(new(NotificationKinds.ProviderUnhealthy, "Qobuz unhealthy", "Offline",
                DedupeKey: "provider_unhealthy:qobuz"));
            DeezSpoTag.Web.Services.Notifications.NotificationEntry? summary = null;
            for (var i = 0; i < 500 && summary is null; i++)
            {
                summary = (await _store.GetAsync()).FirstOrDefault(e => e.EntityType == "public-api");
                if (summary is null) await Task.Delay(10);
            }

            Assert.NotNull(summary);
            Assert.Contains("Qobuz unhealthy", summary!.Body);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreReviewFindingsAreGroupedAndSkippedAfterReview()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:kenyan urban mix", "Kenyan Urban Mix", [], Kind: "unknown", Fields: ["Genre"]));
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "afro|rnb", "Afro Soul / R&B", ["Afro", "R&B"], Fields: ["Style"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        await _store.SavePreferencesAsync(preferences);
        var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
        await service.RaiseGenreBatchAsync("run-1", 1, 1, ["unknown:kenyan urban mix", "afro|rnb"]);
        for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e => e.Kind == NotificationKinds.GenreReviewRequired); i++)
            await Task.Delay(10);
        var entry = Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        Assert.Contains("Kenyan Urban Mix", entry.Body);
        Assert.Contains("Afro Soul / R&B", entry.Body);
        Assert.Contains("https://music.example.test/AutoTag?tab=autotag-genre-intelligence-panel", entry.Body, StringComparison.Ordinal);
        Assert.Equal(entry.Link, "https://music.example.test/AutoTag?tab=autotag-genre-intelligence-panel");
        Assert.Equal("afro|rnb,unknown:kenyan urban mix", entry.EntityId);
        Assert.Equal("genre_review_required:enhancement:run-1:batch:1/1", entry.DedupeKey);

        foreach (var proposal in await genreStore.GetCompositeProposalsAsync("pending"))
            await genreStore.SetCompositeProposalStatusAsync(proposal.Signature, "ignored");

        await service.RaiseGenreBatchAsync("run-2", 1, 1, ["unknown:kenyan urban mix", "afro|rnb"]);
        await Task.Delay(300);
        Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EnhancementBatchFindingsProduceOneAttributedNotificationPerBatch()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:kenyan urban mix", "Kenyan Urban Mix", [], Kind: "unknown", Fields: ["Genre"]));
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "afro|rnb", "Afro Soul / R&B", ["Afro", "R&B"], Fields: ["Style"]));
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:unrelated", "Unrelated", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        await _store.SavePreferencesAsync(preferences);
        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
        await service.RaiseGenreBatchAsync("job-1", 3, 12,
            ["unknown:kenyan urban mix", "afro|rnb", "afro|rnb"]);
        await service.RaiseGenreBatchAsync("job-1", 4, 12, ["unknown:unrelated"]);
        for (var i = 0; i < 200 && (await _store.GetAsync()).Count(e => e.Kind == NotificationKinds.GenreReviewRequired) < 2; i++)
            await Task.Delay(10);

        var entries = (await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired).ToArray();
        Assert.True(entries.Length == 2, string.Join(" | ", entries.Select(e => e.DedupeKey)) + " || all=" + string.Join(" | ", (await _store.GetAsync()).Select(e => e.DedupeKey)));
        var batch3 = Assert.Single(entries, e => e.DedupeKey == "genre_review_required:enhancement:job-1:batch:3/12");
        Assert.Contains("Enhancement batch 3 of 12", batch3.Title, StringComparison.Ordinal);
        Assert.Contains("Kenyan Urban Mix", batch3.Body, StringComparison.Ordinal);
        Assert.Contains("Afro Soul / R&B", batch3.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Unrelated", batch3.Body, StringComparison.Ordinal);
        Assert.Equal(1, batch3.Body.Split("Kenyan Urban Mix", StringSplitOptions.None).Length - 1);
        Assert.Equal(1, batch3.Body.Split("Afro Soul / R&B", StringSplitOptions.None).Length - 1);
        Assert.Contains("https://music.example.test/AutoTag?tab=autotag-genre-intelligence-panel", batch3.Body, StringComparison.Ordinal);
        var batch4 = Assert.Single(entries, e => e.DedupeKey == "genre_review_required:enhancement:job-1:batch:4/12");
        Assert.Contains("Unrelated", batch4.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Kenyan Urban Mix", batch4.Body, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task EmptyBatchAndWholeRunCompletionDoNotEmitGenreSummaries()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:pending", "Pending", [], Kind: "unknown"));
        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseGenreBatchAsync("job-2", 1, 2, []);
            // Library-wide Enhancement completion must not repeat the batch summaries.
            await service.RaiseAsync(new(NotificationKinds.RunCompleted, "Run completed", "ok",
                DedupeKey: "run-2")
            {
                SuppressGenreRecap = true
            });
            for (var i = 0; i < 100; i++) await Task.Delay(10);
            Assert.Empty((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ReviewedFindingsAreExcludedBeforeDelayedBatchDelivery()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:reviewed", "Reviewed", [], Kind: "unknown"));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        await _store.SavePreferencesAsync(preferences);
        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        await service.RaiseGenreBatchAsync("job-3", 1, 1, ["unknown:reviewed"]);
        for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e => e.Kind == NotificationKinds.GenreReviewRequired); i++)
            await Task.Delay(10);
        Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        await service.StopAsync(CancellationToken.None);

        await genreStore.SetCompositeProposalStatusAsync("unknown:reviewed", "ignored");
        using var second = NewService(genreStore);
        await second.StartAsync(CancellationToken.None);
        await second.RaiseGenreBatchAsync("job-4", 1, 1, ["unknown:reviewed"]);
        await Task.Delay(300);
        Assert.Single((await _store.GetAsync()).Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
        await second.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MissingPublicUrlKeepsInAppNotificationAndSuppressesOutbound()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:no-url", "No Url Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.OpenWaBaseUrl = "https://openwa.example.test";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseGenreBatchAsync("no-url-job", 1, 1, ["unknown:no-url"]);
            for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e =>
                     e.Kind == NotificationKinds.GenreReviewRequired); i++)
                await Task.Delay(10);

            var entry = Assert.Single((await _store.GetAsync())
                .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
            Assert.Contains("Open Genre Intelligence to review: /AutoTag?tab=autotag-genre-intelligence-panel",
                entry.Body, StringComparison.Ordinal);
            await Task.Delay(300);
            Assert.Empty(_http.Bodies);
            var deliveries = await _store.GetDeliveryStatusAsync();
            Assert.Empty(deliveries.Items.Where(item => item.EntryId == entry.Id));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task CompletionRecapCoversOrdinaryRunsOnly(bool libraryWide, int expectedRecaps)
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:recap", "Recap Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
                "Enhancement completed", "done")
            {
                DedupeKey = $"run_completed:recap-{libraryWide}",
                SuppressGenreRecap = libraryWide
            });
            for (var i = 0; i < 200; i++) await Task.Delay(10);
            Assert.Equal(expectedRecaps, (await _store.GetAsync())
                .Count(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreBatchSummaryIsDeliveredOutboundWhileItsFindingsRemainPending()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:kenyan urban mix", "Kenyan Urban Mix", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        preferences.OpenWaBaseUrl = "https://openwa.example.test";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.RaiseGenreBatchAsync("job-5", 2, 8, ["unknown:kenyan urban mix"]);
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var sent = Assert.Single(_http.Bodies);
            Assert.Contains("deezspotag_genre_review_required", sent, StringComparison.Ordinal);
            Assert.Contains("Enhancement batch 2 of 8", sent, StringComparison.Ordinal);
            Assert.Contains("Kenyan Urban Mix", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(false, true, 1, "recap-with-run-inapp-off")]
    [InlineData(true, true, 1, "recap-with-all-run-channels-off")]
    [InlineData(true, false, 0, "recap-with-genre-off")]
    public async Task GenreRecapFollowsItsOwnChannelPreferences(
        bool runInApp, bool runWebhook, int expectedEntries, string dedupe)
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:preference", "Preference Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        preferences.Events[NotificationKinds.RunCompleted].InApp = runInApp;
        preferences.Events[NotificationKinds.RunCompleted].Webhook = runWebhook;
        preferences.Events[NotificationKinds.GenreReviewRequired].InApp = expectedEntries > 0;
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = false;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
                "Run completed", "ok") { DedupeKey = dedupe });
            for (var i = 0; i < 200; i++) await Task.Delay(10);
            Assert.Equal(expectedEntries, (await _store.GetAsync())
                .Count(e => e.Kind == NotificationKinds.GenreReviewRequired));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreOutboundOnlyRecapUsesItsOwnWebhookChannel()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:outbound-only", "Outbound Only Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        preferences.OpenWaBaseUrl = "https://openwa.example.test";
        preferences.OpenWaSessionId = "session-1";
        preferences.OpenWaChatId = "chat-1";
        preferences.Provider = NotificationTransportProvider.OpenWa;
        preferences.ProtectedOpenWaApiKey = _store.ProtectOpenWaApiKey("fixture-key");
        preferences.Events[NotificationKinds.RunCompleted].InApp = false;
        preferences.Events[NotificationKinds.RunCompleted].Webhook = false;
        preferences.Events[NotificationKinds.GenreReviewRequired].InApp = false;
        preferences.Events[NotificationKinds.GenreReviewRequired].Webhook = true;
        await _store.SavePreferencesAsync(preferences);

        using var service = NewService(genreStore);
        await service.StartAsync(CancellationToken.None);
        try
        {
            INotificationSink sink = service;
            await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
                "Run completed", "ok") { DedupeKey = "recap-outbound-only" });
            for (var i = 0; i < 200 && _http.Bodies.Count == 0; i++) await Task.Delay(10);
            var sent = Assert.Single(_http.Bodies);
            Assert.Contains("deezspotag_genre_review_required", sent, StringComparison.Ordinal);
            Assert.Contains("Outbound Only Value", sent, StringComparison.Ordinal);
            Assert.Contains("https://music.example.test/AutoTag?tab=autotag-genre-intelligence-panel", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-key", sent, StringComparison.Ordinal);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task GenreRecapIsDurableWhenRunCompletionJobCannotCommit()
    {
        var genreStore = NewGenreStore();
        await genreStore.UpsertCompositeProposalAsync(new PersonalGenreCompositeProposal(
            "unknown:crash-boundary", "Crash Boundary Value", [], Kind: "unknown", Fields: ["Genre"]));
        var preferences = NotificationPreferences.CreateDefault();
        preferences.PublicAppBaseUrl = "https://music.example.test";
        await _store.SavePreferencesAsync(preferences);

        using var producer = NewService(genreStore);
        INotificationSink sink = producer;
        await sink.RaiseAsync(new NotificationRaiseContext(NotificationKinds.RunCompleted,
            "Run completed", "ok") { DedupeKey = "crash-boundary-run" });

        var claimed = await _store.ClaimJobsAsync(5, TimeSpan.FromMinutes(2), "other-owner");
        var job = Assert.Single(claimed);
        // Simulate an interruption that prevents the run-completed job from committing.
        var rejected = job with { Id = "wrong-lease-id" };
        await ProcessJobForTest(producer, rejected);

        await producer.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200 && !(await _store.GetAsync()).Any(e =>
                     e.Kind == NotificationKinds.GenreReviewRequired); i++)
                await Task.Delay(10);
            var recap = Assert.Single((await _store.GetAsync())
                .Where(e => e.Kind == NotificationKinds.GenreReviewRequired));
            Assert.Contains("Crash Boundary Value", recap.Body, StringComparison.Ordinal);
            Assert.DoesNotContain((await _store.GetAsync()), e => e.DedupeKey == "crash-boundary-run");
        }
        finally { await producer.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void TemplateContractIsPublishedInTheRepository()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var doc = File.ReadAllText(Path.Combine(root, "docs", "notifications", "openwa-templates.txt"));
        Assert.Contains("deezspotag_genre_review_required", doc, StringComparison.Ordinal);
        Assert.Contains("*{{title}}*", doc, StringComparison.Ordinal);
        Assert.Contains("*DeezSpoTag · Genre review required*", doc, StringComparison.Ordinal);
        Assert.Contains("POST /api/sessions", doc, StringComparison.Ordinal);
        var ignore = File.ReadAllText(Path.Combine(root, ".gitignore"));
        Assert.Contains("!docs/notifications/openwa-templates.txt", ignore, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedUserGuideTemplatesAndLinksMatchTheAdapterContract()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var guidePath = Path.Combine(root, "docs", "notifications", "openwa-user-guide.md");
        var guide = File.ReadAllText(guidePath);
        var contract = File.ReadAllText(Path.Combine(root, "docs", "notifications", "openwa-templates.txt"));

        // The guide must point at the template contract included in this commit, not the
        // ignored Markdown copy.
        Assert.Contains("(openwa-templates.txt)", guide, StringComparison.Ordinal);
        Assert.Contains("openwa-templates.txt#idempotent-registration-procedure", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("openwa-templates.md", guide, StringComparison.Ordinal);
        var ignore = File.ReadAllText(Path.Combine(root, ".gitignore"));
        Assert.Contains("!docs/notifications/openwa-user-guide.md", ignore, StringComparison.Ordinal);

        var start = guide.IndexOf("```json", StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += "```json".Length;
        var end = guide.IndexOf("```", start, StringComparison.Ordinal);
        Assert.True(end > start);
        using var document = JsonDocument.Parse(guide[start..end]);
        var records = document.RootElement.EnumerateArray().ToArray();
        Assert.Equal(12, records.Length);

        var expectedNames = NotificationKinds.All
            .Select(NotificationTransportAdapter.ResolveOpenWaTemplateName)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var actualNames = records
            .Select(item => item.GetProperty("name").GetString()!)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedNames, actualNames);

        foreach (var record in records)
        {
            Assert.Equal("*{{title}}*\n\n{{body}}", record.GetProperty("body").GetString());
            var header = record.GetProperty("header").GetString()!;
            Assert.StartsWith("*DeezSpoTag · ", header, StringComparison.Ordinal);
            Assert.EndsWith("*", header, StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, record.GetProperty("footer").ValueKind);
        }

        Assert.Contains("deezspotag_genre_review_required", contract, StringComparison.Ordinal);
        Assert.Contains("POST /api/sessions", contract, StringComparison.Ordinal);
        foreach (var privatePattern in new[] { "192.168.", "session-1", "chat-1", "fixture-key" })
        {
            Assert.DoesNotContain(privatePattern, guide, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenWaGenreTemplateSupportsMultipartAndUsesTheConfiguredName()
    {
        var entry = new NotificationEntry
        {
            Id = "genre-entry",
            Kind = NotificationKinds.GenreReviewRequired,
            DedupeKey = "genre-review",
            Title = "Genres/styles need review",
            Body = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"• Finding {i} — needs review"))
        };
        var payloads = NotificationTransportAdapter.BuildOpenWaPayloads(entry, "chat-1");
        Assert.True(payloads.Count > 1);
        foreach (var payload in payloads)
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Assert.Equal("deezspotag_genre_review_required", root.GetProperty("templateName").GetString());
            Assert.Equal("chat-1", root.GetProperty("chatId").GetString());
            Assert.True(root.GetProperty("vars").GetProperty("body").GetString()!.Length <= 3500);
            Assert.False(root.GetProperty("linkPreview").GetBoolean());
        }
    }

    private NotificationService NewService(PersonalGenreStore? genreStore = null)
        => new(_store, new HandlerFactory(_http), new SilentListener(),
            NullLogger<NotificationService>.Instance, genreStore: genreStore);

    private PersonalGenreStore NewGenreStore()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = $"Data Source={Path.Combine(_root, "genre.db")}"
            }).Build();
        return new PersonalGenreStore(configuration);
    }


    private static Task ProcessJobForTest(NotificationService service, NotificationStore.JobRow job)
        => (Task)typeof(NotificationService).GetMethod("ProcessJobAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, [job, CancellationToken.None])!;

    private sealed class SilentListener : IDeezSpoTagListener
    {
        public void Send(string eventName, object? data = null) { }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        }
    }

    private sealed class StubEnvironment(string root) : IWebHostEnvironment, IAppDataRootOverride
    {
        public string? AppDataRoot => root;
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
