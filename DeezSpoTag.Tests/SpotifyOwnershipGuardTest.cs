using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.ArtistLocation;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// A resolved Spotify id may only move between library artists when the profile
/// itself belongs to the requester. Track-evidence resolution can return another
/// artist's profile (a mis-tagged local track filed under a look-alike name such
/// as "22 Savage"/"Tay Savage" for a 21 Savage recording); stealing it made the
/// correct artist lose its catalogue while the wrong row displayed it.
/// </summary>
public sealed class SpotifyOwnershipGuardTest
{
    [Theory]
    // Profile belongs to the requester, current owner is a different artist: move.
    [InlineData("21 Savage", "21 Savage", "Tay Savage", false, false, true)]
    [InlineData("21 Savage", "21 Savage", "22 Savage", false, false, true)]
    // Profile belongs to the owner: a mis-tagged track must not steal it.
    [InlineData("21 Savage", "Tay Savage", "21 Savage", false, false, false)]
    [InlineData("21 Savage", "22 Savage", "21 Savage", false, false, false)]
    // Both names match the profile (duplicate rows): keep owner, merge by hand.
    [InlineData("21 Savage", "21 Savage", "21 Savage", false, false, false)]
    // Profile matches neither name: fail closed.
    [InlineData("21 Savage", "Tay Savage", "22 Savage", false, false, false)]
    // Unknown profile: fail closed.
    [InlineData(null, "21 Savage", "Tay Savage", false, false, false)]
    [InlineData("", "21 Savage", "Tay Savage", false, false, false)]
    // Diacritic-folded name equivalence counts as a requester match.
    [InlineData("Jason Derulo", "Jason Derülo", "Someone Else", false, false, true)]
    // Alias-group membership counts for the requester only.
    [InlineData("Profile Name", "Requester", "Owner", true, false, true)]
    [InlineData("Profile Name", "Requester", "Owner", false, true, false)]
    [InlineData("Profile Name", "Requester", "Owner", true, true, false)]
    public void ShouldMoveSpotifyOwnership_OnlyMovesWhenProfileBelongsToRequester(
        string? profileName, string artistName, string ownerName,
        bool requesterAliasMatch, bool ownerAliasMatch, bool expected)
    {
        Assert.Equal(expected, SpotifyArtistService.ShouldMoveSpotifyOwnership(
            profileName, artistName, ownerName, requesterAliasMatch, ownerAliasMatch));
    }

    [Fact]
    public void ShouldMoveSpotifyOwnership_NeverOverridesUserConfirmedOwner()
    {
        Assert.False(SpotifyArtistService.ShouldMoveSpotifyOwnership(
            "21 Savage", "21 Savage", "Tay Savage", false, false, ownerUserConfirmed: true));
    }

    [Fact]
    public void ClearingLibraryInvalidatesArtistIdKeyedInMemoryEvidence()
    {
        var spotify = (SpotifyArtistService)RuntimeHelpers.GetUninitializedObject(typeof(SpotifyArtistService));
        var albums = new ConcurrentDictionary<long, (DateTimeOffset Stamp, HashSet<string> Titles)>();
        albums[7] = (DateTimeOffset.UtcNow, new HashSet<string> { "Old Artist Album" });
        var paths = new ConcurrentDictionary<long, (DateTimeOffset Stamp, IReadOnlyList<string> Paths)>();
        paths[7] = (DateTimeOffset.UtcNow, new[] { "/old-artist/track.flac" });
        typeof(SpotifyArtistService).GetField("_localAlbumTitleSetCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(spotify, albums);
        typeof(SpotifyArtistService).GetField("_sampleTrackPathsCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(spotify, paths);

        var locations = (MusicBrainzArtistLocationService)RuntimeHelpers.GetUninitializedObject(typeof(MusicBrainzArtistLocationService));
        var cachedLocations = new ConcurrentDictionary<long, ArtistLocationResult?>();
        cachedLocations[7] = new("Old City", "Old City", "Old Country", "OC", "musicbrainz");
        typeof(MusicBrainzArtistLocationService).GetField("_memoryCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(locations, cachedLocations);

        spotify.ClearLibraryArtistCache();
        locations.ClearLibraryArtistCache();

        Assert.Empty(albums);
        Assert.Empty(paths);
        Assert.Empty(cachedLocations);
    }
}
