using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services.Audiomack;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Design 2 (the Spotify tracklist look: per-row thumbnails, explicit badges,
/// constant album column on albums) is the single normal-tracklist design for
/// every source, albums and playlists alike. Top Songs
/// (<c>source=spotify&amp;type=artist</c>) keeps its own design and is guarded
/// out of the matched-cover thumbnail creation. The Monitor Playlist button
/// must not render at all on album tracklists, where monitoring is impossible.
/// </summary>
public sealed class TracklistDesign2ConsistencyGuardrailTest
{
    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Join(TestSourcePaths.RepositoryRoot, Path.Join(parts)));

    private static string Slice(string text, string startMarker, string endMarker)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing start marker: {startMarker}");
        var end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing end marker {endMarker} after {startMarker}");
        return text[start..end];
    }

    [Fact]
    public void AudiomackTracklistPayload_FallsBackToCollectionCoverAndMapsExplicit()
    {
        var method = typeof(AudiomackBrowseApiController).GetMethod(
            "BuildTracklistPayload",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var details = new AudiomackCollectionDetails(
            Type: "album",
            Id: "77832177",
            Title: "Collection Title",
            ArtistName: "Himra",
            ArtistSlug: "himraofficiel",
            Slug: "collection-slug",
            Genre: null,
            Image: "https://i.audiomack.com/collection.webp",
            Url: "https://audiomack.com/himraofficiel/album/collection-slug",
            Tracks:
            [
                // Album songs commonly carry no artwork of their own.
                new AudiomackSongCandidate(
                    Id: "1", Title: "No Artwork", Artist: "Himra", Album: null,
                    Genre: null, Mood: null, Isrc: "ISRC1", Label: null,
                    DurationSeconds: 167, ArtworkUrl: null, ReleasedDate: null,
                    Url: null, UrlSlug: "no-artwork", ArtistSlug: "himraofficiel",
                    UploaderName: "Himra", AlbumId: "77832177")
                {
                    Explicit = "yes"
                },
                new AudiomackSongCandidate(
                    Id: "2", Title: "Own Artwork", Artist: "Himra", Album: null,
                    Genre: null, Mood: null, Isrc: "ISRC2", Label: null,
                    DurationSeconds: 170, ArtworkUrl: "https://i.audiomack.com/track.webp",
                    ReleasedDate: null, Url: null, UrlSlug: "own-artwork",
                    ArtistSlug: "himraofficiel", UploaderName: "Himra", AlbumId: "77832177")
                {
                    Explicit = "no"
                }
            ]);

        var payload = method!.Invoke(null, ["album", details]);
        Assert.NotNull(payload);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        var tracks = document.RootElement.GetProperty("tracks");

        // Thumbnail fallback: the row renderer reads album.cover_medium, so a
        // missing per-track artwork must fall back to the collection image
        // instead of rendering thumbnail-less rows.
        Assert.Equal("https://i.audiomack.com/collection.webp",
            tracks[0].GetProperty("album").GetProperty("cover_medium").GetString());
        Assert.True(tracks[0].GetProperty("explicit_lyrics").GetBoolean());

        // A track's own artwork still wins, and a non-explicit track stays unbadged.
        Assert.Equal("https://i.audiomack.com/track.webp",
            tracks[1].GetProperty("album").GetProperty("cover_medium").GetString());
        Assert.False(tracks[1].GetProperty("explicit_lyrics").GetBoolean());
    }

    [Fact]
    public async Task MatchedDeezerCover_CreatesThumbnailAndKeepsAlbumTitleOnAlbums()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");
        var apply = Slice(view, "function applyDeezerAlbumToRow", "\nfunction updateMatchedRowPreviewControl");

        var harness = """
            const assert = require('node:assert/strict');
            let tracklistType = 'album';
            let topSongsView = false;
            function isSpotifyArtistTopTracksView() { return topSongsView; }
            function normalizeCoverUrl(value) {
                return typeof value === 'string' && /^https?:\/\//i.test(value.trim()) ? value.trim() : '';
            }
            globalThis.document = {
                createElement: (tag) => ({ tagName: tag, className: '', alt: '', loading: '', src: '' })
            };
            """ + apply + """

            function makeRow(withArt) {
                const albumText = { textContent: 'Collection Title' };
                const albumCell = {
                    _onclick: null,
                    querySelector: (s) => s === '.track-cell-text' ? albumText : null,
                    setAttribute: (k, v) => { albumCell._onclick = v; }
                };
                const checkbox = { dataset: {} };
                const titleContent = {
                    children: [],
                    firstChild: { sentinel: true },
                    insertBefore(child) { this.children.push(child); return child; }
                };
                const existingArt = withArt
                    ? { src: '', setAttribute(k, v) { this.src = v; } }
                    : null;
                const row = {
                    dataset: {},
                    querySelector: (s) => {
                        if (s === '.track-checkbox') return checkbox;
                        if (s === 'td.track-album') return albumCell;
                        if (s === '.track-album-art') return existingArt;
                        if (s === '.track-title-content') return titleContent;
                        return null;
                    }
                };
                return { row, albumText, albumCell, checkbox, titleContent, existingArt };
            }

            const details = {
                deezerAlbumId: '855055632',
                deezerAlbumTitle: 'Deezer Single Title',
                deezerAlbumCoverUrl: 'https://cdn-images.dzcdn.net/images/cover/x/500x500.jpg'
            };

            // Album, no thumbnail yet: matched cover creates one; the album
            // column keeps the collection title; download metadata still updates.
            tracklistType = 'album';
            let fixture = makeRow(false);
            applyDeezerAlbumToRow(fixture.row, details);
            assert.equal(fixture.titleContent.children.length, 1, 'matched cover must create the missing thumbnail');
            assert.equal(fixture.titleContent.children[0].className, 'track-album-art');
            assert.equal(fixture.titleContent.children[0].src, details.deezerAlbumCoverUrl);
            assert.equal(fixture.albumText.textContent, 'Collection Title', 'album rows keep the collection title');
            assert.equal(fixture.checkbox.dataset.trackAlbumId, '855055632');
            assert.equal(fixture.checkbox.dataset.trackAlbum, 'Deezer Single Title');
            assert.equal(fixture.albumCell._onclick, "openAlbum('855055632')");

            // Playlist: matched album title replaces the cell, as before.
            tracklistType = 'playlist';
            fixture = makeRow(false);
            applyDeezerAlbumToRow(fixture.row, details);
            assert.equal(fixture.albumText.textContent, 'Deezer Single Title');
            assert.equal(fixture.titleContent.children.length, 1);

            // Existing thumbnail: updated in place, never duplicated.
            tracklistType = 'album';
            fixture = makeRow(true);
            applyDeezerAlbumToRow(fixture.row, details);
            assert.equal(fixture.existingArt.src, details.deezerAlbumCoverUrl);
            assert.equal(fixture.titleContent.children.length, 0);

            // Top Songs: its design is untouched — no thumbnail is created.
            topSongsView = true;
            fixture = makeRow(false);
            applyDeezerAlbumToRow(fixture.row, details);
            assert.equal(fixture.titleContent.children.length, 0, 'Top Songs rows must not gain a thumbnail');
            """;

        var info = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void MonitorButton_IsCompletelyHiddenOnAlbumsAndUnaffectedElsewhere()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");

        // Initial render hides it on albums instead of leaving it disabled.
        var render = Slice(view, "const isPlaylistLike = tracklistLayoutIsPlaylistLike;", "const fallbackAlbumTitle");
        Assert.Contains("tracklistType === 'album') ? 'none'", render, StringComparison.Ordinal);

        // Later state refreshes can never bring it back on an album.
        var update = Slice(view, "async function updateMonitorButtonState()", "\nfunction setIgnoreVisibility");
        Assert.Contains("tracklistType || '').toLowerCase() === 'album'", update, StringComparison.Ordinal);
        Assert.Contains("monitorButton.style.display = 'none';", update, StringComparison.Ordinal);

        // Playlists and Top Songs keep the monitor affordance.
        Assert.Contains("tracklistType === 'playlist'", update, StringComparison.Ordinal);
        Assert.Contains("isSpotifyArtistTopTracksView()", update, StringComparison.Ordinal);
        Assert.Contains("'Monitor Top Songs'", update, StringComparison.Ordinal);
        Assert.Contains("'Monitor Playlist'", update, StringComparison.Ordinal);
    }

    [Fact]
    public void TopSongsDesign_StaysOnItsOwnPath()
    {
        var view = Read("DeezSpoTag.Web", "Views", "Tracklist", "Index.cshtml");

        // The new thumbnail creation is explicitly guarded away from Top Songs.
        var apply = Slice(view, "function applyDeezerAlbumToRow", "\nfunction updateMatchedRowPreviewControl");
        Assert.Contains("!isSpotifyArtistTopTracksView()", apply, StringComparison.Ordinal);

        // Top Songs identity and label are unchanged.
        var identity = Slice(view, "function isSpotifyArtistTopTracksView()", "\nfunction isSpotifyHomeTrendingSourceId");
        Assert.Contains("tracklistType === 'artist'", identity, StringComparison.Ordinal);
    }
}
