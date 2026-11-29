using System;
using System.Text.Json;
using DeezSpoTag.Web.Services.Notifications;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationTransportAdapterTest
{
    [Fact]
    public void UniversalCompatibility_RendersTitleAndBodyIntoOneAppriseBody()
    {
        var payload = NotificationTransportAdapter.BuildPayload(
            Entry("Download Completed", "Thriller was tagged successfully."),
            Preferences(NotificationTransportProvider.Apprise, ApprisePayloadMode.UniversalCompatibility));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = document.RootElement;
        Assert.Equal(
            "*Download Completed* Thriller was tagged successfully.",
            root.GetProperty("body").GetString());
        Assert.False(root.TryGetProperty("title", out _));
        Assert.False(root.TryGetProperty("type", out _));
        Assert.False(root.TryGetProperty("entityId", out _));
    }

    [Fact]
    public void NativeTitleBody_MergesTitleIntoBodyAndSendsTypeWithoutASeparateTitle()
    {
        var payload = NotificationTransportAdapter.BuildPayload(
            Entry("Download Completed", "Thriller was tagged successfully.", NotificationKinds.RunCompleted),
            Preferences(NotificationTransportProvider.Apprise, ApprisePayloadMode.NativeTitleBody));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = document.RootElement;
        Assert.Equal(
            "*Download Completed* Thriller was tagged successfully.",
            root.GetProperty("body").GetString());
        Assert.Equal("success", root.GetProperty("type").GetString());
        Assert.False(root.TryGetProperty("title", out _));
        Assert.False(root.TryGetProperty("entityId", out _));
    }

    [Fact]
    public void GenericWebhook_PreservesTheRichInternalModel()
    {
        var payload = NotificationTransportAdapter.BuildPayload(
            Entry("Download Completed", "Thriller was tagged successfully.", NotificationKinds.RunCompleted, "track-1"),
            Preferences(NotificationTransportProvider.GenericWebhook, ApprisePayloadMode.UniversalCompatibility));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var root = document.RootElement;
        Assert.Equal("Download Completed", root.GetProperty("title").GetString());
        Assert.Equal("Thriller was tagged successfully.", root.GetProperty("body").GetString());
        Assert.Equal("success", root.GetProperty("type").GetString());
        Assert.Equal("track-1", root.GetProperty("entityId").GetString());
        Assert.Equal(NotificationKinds.RunCompleted, root.GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("Download Completed", "", "*Download Completed*")]
    [InlineData("Download Completed", "Download Completed", "*Download Completed*")]
    [InlineData("", "Thriller was tagged successfully.", "Thriller was tagged successfully.")]
    public void UniversalBody_DoesNotDuplicateAnEmptyOrIdenticalTitle(string title, string body, string expected)
    {
        Assert.Equal(expected, NotificationTransportAdapter.RenderUniversalBody(title, body));
    }

    [Fact]
    public void ExistingWebhookUrlWithoutProvider_StaysGenericSoCurrentPayloadsKeepWorking()
    {
        var preferences = new NotificationPreferences { WebhookUrl = "https://ntfy.sh/topic" };
        preferences.EnsureDefaults();

        Assert.Equal(NotificationTransportProvider.GenericWebhook, preferences.ResolvedProvider);
        Assert.Equal(ApprisePayloadMode.UniversalCompatibility, preferences.ResolvedApprisePayloadMode);
    }

    [Fact]
    public void ExistingAppriseNotifyUrlWithoutProvider_UsesAppriseSoTitleIsMergedIntoBody()
    {
        var preferences = new NotificationPreferences { WebhookUrl = "http://192.168.1.10:8180/notify/deezspotag" };
        preferences.EnsureDefaults();

        Assert.Equal(NotificationTransportProvider.Apprise, preferences.ResolvedProvider);
        var payload = NotificationTransportAdapter.BuildPayload(
            Entry("Download Completed", "Thriller was tagged successfully."),
            preferences);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        Assert.Equal(
            "*Download Completed* Thriller was tagged successfully.",
            document.RootElement.GetProperty("body").GetString());
        Assert.False(document.RootElement.TryGetProperty("title", out _));
    }

    [Fact]
    public void NewPreferences_DefaultToAppriseUniversalCompatibility()
    {
        var preferences = NotificationPreferences.CreateDefault();

        Assert.Equal(NotificationTransportProvider.Apprise, preferences.ResolvedProvider);
        Assert.Equal(ApprisePayloadMode.UniversalCompatibility, preferences.ResolvedApprisePayloadMode);
    }

    [Fact]
    public void OpenWaMapsEveryEventAndPreservesTheGeneratedTitleAndBody()
    {
        Assert.Equal(11, NotificationKinds.All.Count);
        foreach (var kind in NotificationKinds.All)
        {
            var entry = Entry("Could not download One Dance — Drake",
                "All enabled sources were tried, but none completed the download.", kind);
            using var document = JsonDocument.Parse(Assert.Single(NotificationTransportAdapter.BuildOpenWaPayloads(entry, "test-chat")));
            var root = document.RootElement;
            Assert.Equal("deezspotag_" + kind, root.GetProperty("templateName").GetString());
            Assert.Equal("deezspotag_" + kind, NotificationTransportAdapter.ResolveOpenWaTemplateName($" {kind.ToUpperInvariant()} "));
            Assert.Equal("test-chat", root.GetProperty("chatId").GetString());
            Assert.Equal(entry.Title, root.GetProperty("vars").GetProperty("title").GetString());
            Assert.Equal(entry.Body, root.GetProperty("vars").GetProperty("body").GetString());
            Assert.False(root.GetProperty("linkPreview").GetBoolean());
            Assert.False(root.TryGetProperty("text", out _));
        }
    }

    [Fact]
    public void OpenWaPreservesLongTitlesAndDoesNotSplitSurrogatePairs()
    {
        var title = new string('t', 257);
        var body = new string('b', 3240) + "🎵tail";
        var payloads = NotificationTransportAdapter.BuildOpenWaPayloads(Entry(title, body), "test-chat");
        Assert.Equal(2, payloads.Count);
        using var first = JsonDocument.Parse(payloads[0]);
        using var second = JsonDocument.Parse(payloads[1]);
        var firstVars = first.RootElement.GetProperty("vars");
        var secondVars = second.RootElement.GetProperty("vars");
        Assert.Equal("Run completed [1/2]", firstVars.GetProperty("title").GetString());
        Assert.Equal("Run completed [2/2]", secondVars.GetProperty("title").GetString());
        Assert.Equal($"{title}\n\n{body[..3240]}", firstVars.GetProperty("body").GetString());
        Assert.Equal("🎵tail", secondVars.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("Run finished", " Run finished ", "Run finished")]
    [InlineData(" ", "", "Run completed")]
    public void OpenWaOmitsRepeatedBodyAndFallsBackForBlankTitle(string title, string body, string expectedTitle)
    {
        using var document = JsonDocument.Parse(Assert.Single(
            NotificationTransportAdapter.BuildOpenWaPayloads(Entry(title, body), "test-chat")));
        var vars = document.RootElement.GetProperty("vars");
        Assert.Equal(expectedTitle, vars.GetProperty("title").GetString());
        Assert.Equal(string.Empty, vars.GetProperty("body").GetString());
    }

    [Fact]
    public void OpenWaRejectsUnknownEventsAndMissingChat()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            NotificationTransportAdapter.BuildOpenWaPayloads(Entry("Title", "Detail", "unknown"), "test-chat"));
        Assert.Throws<ArgumentException>(() =>
            NotificationTransportAdapter.BuildOpenWaPayloads(Entry("Title", "Detail"), " "));
    }

    private static NotificationPreferences Preferences(
        NotificationTransportProvider provider,
        ApprisePayloadMode mode)
        => new()
        {
            Provider = provider,
            AppriseMode = mode
        };

    private static NotificationEntry Entry(
        string title,
        string body,
        string kind = NotificationKinds.RunCompleted,
        string? entityId = null)
        => new()
        {
            Id = "id-1",
            Kind = kind,
            DedupeKey = "test",
            Title = title,
            Body = body,
            EntityId = entityId,
            LastSeenUtc = DateTimeOffset.Parse("2026-08-19T12:00:00Z")
        };
    [Fact]
    public void FailedRunIsNotClassifiedAsWebhookSuccess()
        => Assert.Equal("warning", NotificationTransportAdapter.ResolveType(
            Entry("Run failed", "Failure") with { Severity = NotificationSeverity.Warning }));

}
