using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Spotify lyrics authentication must fail operational, never track-shaped: a timed-out
/// web-player warm-up may not abort the token request, and a failed web-player token falls
/// back to the configured librespot blob instead of giving up.
/// </summary>
public sealed class SpotifyLyricsAuthFallbackTest
{
    [Fact]
    public async Task WebPlayerWarmUpTimeout_DoesNotAbortTheTokenRequest()
    {
        // The warm-up GET of open.spotify.com is best-effort by design ("token request will
        // still run"), but its catch filter let a warm-up timeout escape and kill the token
        // request - so every Spotify lyrics attempt died before using the track ID.
        using var handler = new WebPlayerHandler(warmUpDelay: TimeSpan.FromSeconds(5));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1) };

        var response = await InvokeRequestWebPlayerAccessTokenAsync(client);

        Assert.True(
            GetResponseProperty<bool>(response, "IsSuccess"),
            $"token response error: {GetResponseProperty<object?>(response, "ErrorSnippet")}");
        Assert.Equal("lyrics-token", GetResponseProperty<string?>(response, "AccessToken"));
    }

    [Fact]
    public async Task WebPlayerTokenFailure_AttemptsTheLibrespotBlob()
    {
        var provider = CreateProvider();
        var state = new SpotifyUserAuthState
        {
            Accounts =
            [
                new SpotifyUserAccount
                {
                    Name = "acct",
                    WebPlayerBlobPath = MissingPath("web"),
                    LibrespotBlobPath = MissingPath("librespot")
                }
            ]
        };

        var resolution = await InvokeResolveTokenFromStateAsync(provider, state);

        Assert.Null(resolution.Token);
        // The observable defect: the librespot blob is attempted as a fallback instead of the
        // provider giving up at the failed web-player branch. Both fixture blobs are missing,
        // so the attempt returns no token - but the source proves the fallback ran.
        Assert.Equal("librespot", resolution.Source);
    }

    [Fact]
    public async Task NoUsableBlob_NeverAttemptsAnything()
    {
        var provider = CreateProvider();
        var state = new SpotifyUserAuthState
        {
            Accounts = [new SpotifyUserAccount { Name = "acct" }]
        };

        var resolution = await InvokeResolveTokenFromStateAsync(provider, state);

        Assert.Null(resolution.Token);
        Assert.Equal("none", resolution.Source);
    }

    // ------------------------------------------------------------------ harness

    private static SpotifyLyricsAuthProvider CreateProvider()
        => CreateUninitialized<SpotifyLyricsAuthProvider>(("_blobService", CreateBlobService()),
            ("_logger", NullLogger<SpotifyLyricsAuthProvider>.Instance));

    private static SpotifyBlobService CreateBlobService()
        => CreateUninitialized<SpotifyBlobService>(("_logger", NullLogger<SpotifyBlobService>.Instance));

    private static T CreateUninitialized<T>(params (string Field, object? Value)[] fields)
    {
        var instance = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        foreach (var (field, value) in fields)
        {
            typeof(T).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(instance, value);
        }

        return instance;
    }

    private static async Task<object> InvokeRequestWebPlayerAccessTokenAsync(HttpClient client)
    {
        var method = typeof(SpotifyBlobService).GetMethod("RequestWebPlayerAccessTokenAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(null, [client, CancellationToken.None])!;
        await task.ConfigureAwait(false);
        return GetResponseProperty<object?>(task, "Result")!;
    }

    private static async Task<LyricsTokenResolutionView> InvokeResolveTokenFromStateAsync(
        SpotifyLyricsAuthProvider provider, SpotifyUserAuthState state)
    {
        var method = typeof(SpotifyLyricsAuthProvider).GetMethod("ResolveTokenFromStateAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ResolveTokenFromStateAsync is not implemented yet.");
        var task = (Task)method.Invoke(provider, [state, CancellationToken.None])!;
        await task.ConfigureAwait(false);
        var resolution = GetResponseProperty<object?>(task, "Result")!;
        return new LyricsTokenResolutionView(
            GetResponseProperty<SpotifyLyricsAuthToken?>(resolution, "Token"),
            GetResponseProperty<string?>(resolution, "Source") ?? "missing-source");
    }

    private static T GetResponseProperty<T>(object instance, string name)
        => (T)(instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
               ?? throw new InvalidOperationException($"Property {name} missing on {instance.GetType().Name}"))
            .GetValue(instance)!;

    private static string MissingPath(string label)
        => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "spotify-lyrics-auth-missing-" + label + "-" + Guid.NewGuid().ToString("N"));

    private readonly record struct LyricsTokenResolutionView(SpotifyLyricsAuthToken? Token, string Source);

    /// <summary>
    /// Serves the two hosts the web-player token path touches: the open.spotify.com warm-up
    /// (slow enough to time out) and the /api/token request (fast, with a token).
    /// </summary>
    private sealed class WebPlayerHandler(TimeSpan warmUpDelay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Equals("/api/token", StringComparison.Ordinal))
            {
                var body = JsonSerializer.Serialize(new
                {
                    accessToken = "lyrics-token",
                    clientId = "fixture-client",
                    country = "US"
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            // The warm-up is the root path of open.spotify.com; matching it exactly keeps a
            // future extra request from accidentally receiving warm-up behavior.
            if (request.RequestUri.Host.Equals("open.spotify.com", StringComparison.OrdinalIgnoreCase)
                && path.Equals("/", StringComparison.Ordinal))
            {
                await Task.Delay(warmUpDelay, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>warm</html>", Encoding.UTF8, "text/html")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
