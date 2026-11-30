using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared.Utils;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class SonarDownloadD4RegressionTest
{
    [Fact]
    public async Task DownloadFileAsync_StopsAfterFourAttemptsAndPreservesTheTerminalIOException()
    {
        var root = CreateTempRoot();
        var requests = 0;
        using var client = new HttpClient(new StubHandler((_, _) =>
        {
            requests++;
            throw new IOException("persistent transfer failure");
        }));

        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => DownloadStreamHelper.DownloadFileAsync(
                client,
                "https://audio.invalid/resume-budget",
                Path.Combine(root, "track.flac"),
                null,
                CancellationToken.None));

            Assert.Equal(4, requests);
            Assert.Equal("persistent transfer failure", failure.Message);
            Assert.False(File.Exists(Path.Combine(root, "track.flac")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadFileAsync_CorruptCheckpointRestartsWithoutResumingStaleBytes()
    {
        var root = CreateTempRoot();
        var outputPath = Path.Combine(root, "track.flac");
        var partialPath = outputPath + ".partial";
        var checkpointPath = partialPath + ".checkpoint.json";
        await File.WriteAllBytesAsync(partialPath, [90, 91, 92]);
        await File.WriteAllTextAsync(checkpointPath, "{not-json");
        var requests = 0;
        using var client = new HttpClient(new StubHandler((request, _) =>
        {
            requests++;
            Assert.Null(request.Headers.Range);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            });
        }));

        try
        {
            await DownloadStreamHelper.DownloadFileAsync(
                client,
                "https://audio.invalid/corrupt-checkpoint",
                outputPath,
                null,
                CancellationToken.None);

            Assert.Equal(1, requests);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(outputPath));
            Assert.False(File.Exists(partialPath));
            Assert.False(File.Exists(checkpointPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "deezspotag-sonar-d4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
