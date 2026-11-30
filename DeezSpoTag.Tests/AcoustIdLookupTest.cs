using System.Collections.Generic;
using System.Text.Json;
using DeezSpoTag.Web.Services.AutoTag;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class AcoustIdLookupTest
{
    [Fact]
    public void LookupResponse_ParsesRecordingCandidates()
    {
        const string json = """
        {
          "status": "ok",
          "results": [
            {
              "score": 0.93,
              "duration": 212,
              "recordings": [
                {
                  "id": "rec-1",
                  "title": "Song A",
                  "duration": 212,
                  "artists": [ { "name": "Artist A" } ],
                  "releases": [ { "title": "Album A", "date": { "year": "2020" } } ]
                }
              ]
            },
            {
              "score": 0.5,
              "recordings": [ { "id": "rec-2", "title": "Song B" } ]
            }
          ]
        }
        """;

        var response = Assert.IsType<AcoustIdLookupResponse>(JsonSerializer.Deserialize<AcoustIdLookupResponse>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }));
        var results = Assert.IsType<List<AcoustIdResult>>(response.Results);
        var recordings = Assert.IsType<List<AcoustIdRecording>>(results[0].Recordings);
        Assert.NotEmpty(recordings);
        var recording = recordings[0];
        var releases = Assert.IsType<List<AcoustIdRelease>>(recording.Releases);
        Assert.NotEmpty(releases);
        var release = releases[0];
        var releaseDate = Assert.IsType<AcoustIdReleaseDate>(release.Date);

        Assert.Equal("ok", response.Status);
        Assert.Equal(2, results.Count);
        Assert.Equal(0.93, results[0].Score);
        Assert.Equal("rec-1", recording.Id);
        Assert.Equal("Album A", release.Title);
        Assert.Equal("2020", releaseDate.Year);
    }

    [Fact]
    public void LookupResponse_ParsesErrorPayload()
    {
        const string json = """
        {
          "status": "error",
          "error": { "code": 6, "message": "fingerprint not found" }
        }
        """;

        var response = JsonSerializer.Deserialize<AcoustIdLookupResponse>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(response);
        Assert.Equal("error", response!.Status);
        Assert.Equal("fingerprint not found", response.Error?.Message);
        Assert.Null(response.Results);
    }
}