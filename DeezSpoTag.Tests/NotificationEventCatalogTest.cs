using System.IO;
using System.Linq;
using DeezSpoTag.Web.Services.Notifications;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class NotificationEventCatalogTest
{
    [Fact]
    public void CatalogCoversEveryKindWithALabelAndDescription()
    {
        Assert.Equal(NotificationKinds.All.Count, NotificationEventCatalog.All.Count);
        Assert.All(NotificationEventCatalog.All, descriptor =>
        {
            Assert.Contains(descriptor.Kind, NotificationKinds.All);
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Label));
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description));
            Assert.True(descriptor.DefaultInApp);
            Assert.False(descriptor.DefaultWebhook);
        });
    }

    [Fact]
    public void KindsAreMatchedCaseInsensitivelyAndUnknownKindsAreRejected()
    {
        Assert.True(NotificationEventCatalog.IsKnown("PROVIDER_UNHEALTHY"));
        Assert.True(NotificationKinds.IsKnown(" download_failed "));
        Assert.False(NotificationKinds.IsKnown("not_a_kind"));
        Assert.Null(NotificationEventCatalog.Find(null));
    }

    [Fact]
    public void OnlyUpdateAnnouncementsHaveA48HourCooldown()
    {
        var update = NotificationEventCatalog.Find(NotificationKinds.AppUpdateAvailable);
        Assert.NotNull(update);
        Assert.Equal(System.TimeSpan.FromHours(48), update!.AnnouncementInterval);
        var publicApiUpdate = NotificationEventCatalog.Find(NotificationKinds.PublicApiUpdateAvailable);
        Assert.NotNull(publicApiUpdate);
        Assert.Equal(System.TimeSpan.FromHours(48), publicApiUpdate!.AnnouncementInterval);
        Assert.DoesNotContain(NotificationEventCatalog.All, descriptor =>
            descriptor.AnnouncementInterval.HasValue
            && descriptor.Kind != NotificationKinds.AppUpdateAvailable
            && descriptor.Kind != NotificationKinds.PublicApiUpdateAvailable);
    }

    [Fact]
    public void VerificationIsStickyAndNeverAutoCloses()
    {
        var descriptor = NotificationEventCatalog.Find(NotificationKinds.VerificationRequired);
        Assert.NotNull(descriptor);
        Assert.True(descriptor!.Sticky);
        Assert.Equal(System.Threading.Timeout.InfiniteTimeSpan, descriptor.ReopenAfter);
    }

    [Fact]
    public void DedupeKeysAreBuiltFromKindScopeAndEntity()
    {
        Assert.Equal(
            "download_failed:qobuz:track-1",
            NotificationEventCatalog.BuildKey("download_failed", null, "track-1", "qobuz"));
        Assert.Equal(
            "download_failed:qobuz:track:track-1",
            NotificationEventCatalog.BuildKey("download_failed", "track", "track-1", "qobuz"));
        Assert.Equal("run_completed", NotificationEventCatalog.BuildKey("run_completed"));
    }

    [Fact]
    public void SettingsRowsAreRenderedFromTheCatalogRatherThanADuplicatedLabelMap()
    {
        var root = ResolveRepoRoot();
        var settings = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web/Views/Settings/Index.cshtml"));
        var partial = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web/Views/Settings/_NotificationEventRows.cshtml"));

        Assert.Contains("_NotificationEventRows", settings);
        Assert.DoesNotContain("NOTIFICATION_EVENT_LABELS", settings);
        Assert.Contains("NotificationEventCatalog.All", settings);
        Assert.Contains("@model IReadOnlyList<NotificationEventDescriptor>", partial);
        Assert.All(NotificationEventCatalog.All, descriptor =>
            Assert.Contains("item.Kind", partial, System.StringComparison.Ordinal));
    }

    private static string ResolveRepoRoot()
    {
        var directory = System.AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Join(directory, "DeezSpoTag.Web", "DeezSpoTag.Web.csproj")))
        {
            directory = Directory.GetParent(directory)?.FullName;
        }

        return directory ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
