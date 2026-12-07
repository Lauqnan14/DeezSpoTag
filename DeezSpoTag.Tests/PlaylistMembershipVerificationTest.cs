using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PlaylistMembershipVerificationTest
{
    [Theory]
    [InlineData(50, 50, true, true)]
    [InlineData(50, 49, true, false)]
    [InlineData(0, 0, true, true)]
    public void IsResolvedMembershipVerified_UsesResolvedIdentitiesOnly(
        int resolved,
        int verified,
        bool writeComplete,
        bool expected)
    {
        Assert.Equal(
            expected,
            DeezSpoTag.Web.Services.PlaylistSyncService.IsResolvedMembershipVerified(
                resolved,
                verified,
                writeComplete));
    }

    [Fact]
    public void HasUnresolvedTargetIdentities_KeepsSourceVersusResolvedMeaning()
    {
        Assert.True(DeezSpoTag.Web.Services.PlaylistSyncService.HasUnresolvedTargetIdentities(267, 50));
        Assert.False(DeezSpoTag.Web.Services.PlaylistSyncService.HasUnresolvedTargetIdentities(50, 50));
        Assert.True(DeezSpoTag.Web.Services.PlaylistSyncService.IsResolvedMembershipVerified(50, 50));
        Assert.False(DeezSpoTag.Web.Services.PlaylistSyncService.IsResolvedMembershipVerified(50, 49));
        Assert.True(DeezSpoTag.Web.Services.PlaylistSyncService.IsResolvedMembershipVerified(0, 0));
    }

    [Theory]
    [InlineData(true, true, true, "Jellyfin playlist created.")]
    [InlineData(false, true, true, "Jellyfin playlist already exists.")]
    [InlineData(true, false, true, "Jellyfin playlist created. Name/description did not verify.")]
    [InlineData(true, true, false, "Jellyfin playlist created. Artwork was not applied (no cached cover yet, or the update failed).")]
    [InlineData(true, false, false, "Jellyfin playlist created. Name/description did not verify. Artwork was not applied (no cached cover yet, or the update failed).")]
    public void BuildProvisioningMessage_ReportsCreationAndVerificationState(
        bool created,
        bool metadataSynced,
        bool artworkSynced,
        string expected)
    {
        Assert.Equal(
            expected,
            DeezSpoTag.Web.Services.PlaylistSyncService.BuildProvisioningMessage(
                "Jellyfin",
                created,
                metadataSynced,
                artworkSynced));
    }

}
