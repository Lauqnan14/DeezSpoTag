using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services.Audiomack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class AutoTagExtractionCallerTest
{
    [Fact]
    public void AudiomackSignedSearch_UsesHmacSha1AndSortedOAuthParameters()
    {
        var credentials = new AudiomackWebCredentials(
            "https://api.audiomack.test/v1/", "consumer-key", "consumer-secret");
        var url = AudiomackApiClient.BuildSignedUrl(credentials, "search",
            new Dictionary<string, string> { ["q"] = "Song Title", ["type"] = "songs" });
        var uri = new Uri(url);
        var parameters = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(parts => Uri.UnescapeDataString(parts[0]), parts => Uri.UnescapeDataString(parts[1]));
        var signature = parameters["oauth_signature"];
        Assert.Equal("HMAC-SHA1", parameters["oauth_signature_method"]);
        Assert.Equal("consumer-key", parameters["oauth_consumer_key"]);
        Assert.Equal("songs", parameters["type"]);

        var baseUrl = $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
        var signatureParameters = parameters
            .Where(pair => pair.Key != "oauth_signature")
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}");
        var parameterString = string.Join("&", signatureParameters);
        var signatureBase = string.Join("&", "GET", Uri.EscapeDataString(baseUrl), Uri.EscapeDataString(parameterString));
        using var hmac = new HMACSHA1(Encoding.ASCII.GetBytes($"{Uri.EscapeDataString(credentials.ConsumerSecret)}&"));
        var expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.ASCII.GetBytes(signatureBase)));

        Assert.Equal(expected, signature);
    }

    [Fact]
    public async Task AudiomackSearch_RefreshesRejectedCredentialsOnceAndPreservesNativeRequest()
    {
        var handler = new SignedSearchHandler();
        var factory = new SearchHttpFactory(handler);
        var provider = new AudiomackWebCredentialsProvider(factory, NullLogger<AudiomackWebCredentialsProvider>.Instance);
        var client = new AudiomackApiClient(factory, provider, NullLogger<AudiomackApiClient>.Instance);

        var songs = await client.SearchSongsAsync("Song Title", 5, CancellationToken.None);

        var song = Assert.Single(songs);
        Assert.Equal("123", song.Id);
        Assert.Equal(2, handler.DiscoveryRequests);
        Assert.Equal(2, handler.ApiRequests);
        Assert.All(handler.ApiQueries, query =>
        {
            Assert.Equal("songs", query["type"]);
            Assert.Equal("Song Title", query["q"]);
            Assert.Equal("HMAC-SHA1", query["oauth_signature_method"]);
        });
        Assert.All(handler.UserAgents, value => Assert.Contains("Mozilla/5.0", value, StringComparison.Ordinal));
        Assert.All(handler.Accepts, value => Assert.Contains("application/json", value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AudiomackSearch_CallerCancellationPropagatesThroughCredentialDiscovery()
    {
        var handler = new SignedSearchHandler();
        var factory = new SearchHttpFactory(handler);
        var provider = new AudiomackWebCredentialsProvider(factory, NullLogger<AudiomackWebCredentialsProvider>.Instance);
        var client = new AudiomackApiClient(factory, provider, NullLogger<AudiomackApiClient>.Instance);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SearchSongsAsync("Song Title", 5, cancellation.Token));
    }

    private sealed class SearchHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SignedSearchHandler : HttpMessageHandler
    {
        public int DiscoveryRequests { get; private set; }
        public int ApiRequests { get; private set; }
        public List<Dictionary<string, string>> ApiQueries { get; } = [];
        public List<string> UserAgents { get; } = [];
        public List<string> Accepts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri!.Host == "audiomack.com")
            {
                DiscoveryRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """API_CONSUMER_KEY:"consumer-key",API_CONSUMER_SECRET:"abcdef1234567890",API_PUBLIC_API_URL:"https://api.audiomack.test/v1/" """)
                });
            }

            UserAgents.Add(request.Headers.UserAgent.ToString());
            Accepts.Add(string.Join(",", request.Headers.Accept.Select(value => value.MediaType)));
            ApiRequests++;
            var query = request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split('=', 2))
                .ToDictionary(parts => Uri.UnescapeDataString(parts[0]), parts => Uri.UnescapeDataString(parts[1]));
            ApiQueries.Add(query);
            if (ApiRequests == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[{"id":123,"title":"Song Title","artist":"Artist","type":"song"}]}""")
            });
        }
    }
}
