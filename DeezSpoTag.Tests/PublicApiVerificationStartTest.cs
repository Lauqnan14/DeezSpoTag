using System;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PublicApiVerificationStartTest
{
    [Fact]
    public async Task VerificationUrl_ReturnsUnauthenticatedResult()
    {
        var result = await PublicApiVerificationStart.StartAsync(
            "amazon",
            (_, _) => Task.FromResult<string?>("https://verify.example.test/session"),
            EmptyProvider(),
            "https://app.example.test",
            CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(ok.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.False(json.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal("https://verify.example.test/session", json.RootElement.GetProperty("verificationUrl").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("releasedFailedItems").GetInt32());
    }

    [Fact]
    public async Task NoVerificationUrl_ReportsAuthenticatedSession()
    {
        var seenBaseUrl = string.Empty;
        var result = await PublicApiVerificationStart.StartAsync(
            "qobuz",
            (_, baseUrl) => { seenBaseUrl = baseUrl; return Task.FromResult<string?>(null); },
            EmptyProvider(),
            "https://app.example.test",
            CancellationToken.None,
            deferRetry: true);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var json = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(ok.Value, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        Assert.True(json.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal("https://app.example.test", seenBaseUrl);
    }

    [Fact]
    public async Task RateLimit_Returns429WithRetryAfter()
    {
        var result = await PublicApiVerificationStart.StartAsync(
            "tidal",
            (_, _) => throw new ZarzSessionRateLimitException("slow down", 42),
            EmptyProvider(),
            "https://app.example.test",
            CancellationToken.None);
        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(429, error.StatusCode);
    }

    private static IServiceProvider EmptyProvider() => new ServiceCollection().BuildServiceProvider();

    [Theory]
    [InlineData("amazon")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    public async Task VerificationSuccessResetsTheIncidentEvenWhenQueueRetryIsDeferred(string slug)
    {
        var sink = new RecordingSink();
        await using var services = new ServiceCollection().AddSingleton<INotificationSink>(sink).BuildServiceProvider();
        await PublicApiVerificationStart.StartAsync(slug, (_, _) => Task.FromResult<string?>("https://verify.example.test"),
            services, "https://app.example.test", CancellationToken.None, deferRetry: true);
        Assert.Null(sink.ResolvedKey);

        Assert.Equal(0, await PublicApiVerificationRetry.OnVerifiedAsync(slug, services, CancellationToken.None, deferRetry: true));
        Assert.Equal($"verification_required:{slug}", sink.ResolvedKey);
    }

    private sealed class RecordingSink : INotificationSink
    {
        public string? ResolvedKey { get; private set; }

        public ValueTask RaiseAsync(NotificationRaiseContext context, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ResolveAsync(string dedupeKey, bool manuallyResolved, string? recoveryTitle = null,
            string? recoveryBody = null, CancellationToken cancellationToken = default)
        {
            ResolvedKey = dedupeKey;
            return ValueTask.CompletedTask;
        }
    }
}
