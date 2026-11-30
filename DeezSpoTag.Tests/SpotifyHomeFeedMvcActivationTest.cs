using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Hubs;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Drives the real MVC pipeline (routing, authorization filters and controller activation) over
/// HTTP for the two homepage endpoints. Directly constructing the controller cannot catch an
/// activation ambiguity, so these tests deliberately go through a live Kestrel test host.
/// </summary>
[Collection(nameof(SpotifyHomeFeedLoadingCollection))]
public sealed class SpotifyHomeFeedMvcActivationTest
{
    private const string AuthenticationScheme = "HomeFeedActivationTest";
    private const string BrowseJson = """
        {"data":{"browseV2":{"data":{"sections":[{"data":{"title":"Genres"},"sectionItems":{"items":[{"content":{"data":{"uri":"spotify:genre:pop","name":"Pop"}}}]}}]}}}}
        """;

    [Fact]
    public async Task BothHomepageRoutesActivateThroughMvcWithRegisteredRealtimeHub()
    {
        var provider = new BrowseHandler();
        var fixture = new SpotifyHomeFeedCacheLoadingTest.Fixture(providerHandler: provider);
        try
        {
            await fixture.PrimeFreshCacheAsync("default", "Activation Song");
            await using var host = await StartAsync(fixture, authenticated: true);

            var sections = await host.Client.GetAsync("/api/spotify/home-feed/sections");
            AssertJsonSuccess(sections);
            Assert.Contains("Activation Song", await sections.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var browse = await host.Client.GetAsync("/api/spotify/home-feed/browse");
            AssertJsonSuccess(browse);
            using var browseJson = JsonDocument.Parse(await browse.Content.ReadAsStringAsync());
            var categories = browseJson.RootElement.GetProperty("categories");
            Assert.True(categories.GetArrayLength() > 0, "a populated category catalog must reach the response");
            Assert.Contains("Pop", JsonSerializer.Serialize(categories), StringComparison.Ordinal);

            // The two requests must have reached the intended actions through MVC activation.
            Assert.Equal(2, host.Activator.Activated.Count);
            Assert.Contains(host.Activator.Activated,
                a => a.Action == "GetHomeFeedSections"
                     && a.Template?.EndsWith("/sections", StringComparison.Ordinal) == true);
            Assert.Contains(host.Activator.Activated,
                a => a.Action == "GetBrowseCategories"
                     && a.Template?.EndsWith("/browse", StringComparison.Ordinal) == true);
            foreach (var activated in host.Activator.Activated)
            {
                Assert.Same(host.Hub, ReadUpdateHub(activated.Controller));
            }
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task ProviderFailureKeepsDocumentedJsonFailureContract()
    {
        var fixture = new SpotifyHomeFeedCacheLoadingTest.Fixture(
            providerHandler: new BrowseHandler(fail: true));
        try
        {
            await using var host = await StartAsync(fixture, authenticated: true);

            var sections = await host.Client.GetAsync("/api/spotify/home-feed/sections");
            AssertJsonSuccess(sections);
            using var sectionsJson = JsonDocument.Parse(await sections.Content.ReadAsStringAsync());
            Assert.False(sectionsJson.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(0, sectionsJson.RootElement.GetProperty("sections").GetArrayLength());

            var browse = await host.Client.GetAsync("/api/spotify/home-feed/browse");
            AssertJsonSuccess(browse);
            using var browseJson = JsonDocument.Parse(await browse.Content.ReadAsStringAsync());
            Assert.False(browseJson.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("Spotify browse categories unavailable.",
                browseJson.RootElement.GetProperty("error").GetString());
            Assert.Equal(0, browseJson.RootElement.GetProperty("categories").GetArrayLength());
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task BothHomepageRoutesRejectUnauthenticatedRequests()
    {
        var fixture = new SpotifyHomeFeedCacheLoadingTest.Fixture(providerHandler: new BrowseHandler());
        try
        {
            await using var host = await StartAsync(fixture, authenticated: false);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/spotify/home-feed/sections");
            request.Headers.Add("X-Forwarded-For", "203.0.113.5");
            var sections = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, sections.StatusCode);
            Assert.Contains("Authentication required.", await sections.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using var browseRequest = new HttpRequestMessage(HttpMethod.Get, "/api/spotify/home-feed/browse");
            browseRequest.Headers.Add("X-Forwarded-For", "203.0.113.5");
            var browse = await host.Client.SendAsync(browseRequest);
            Assert.Equal(HttpStatusCode.Unauthorized, browse.StatusCode);
            Assert.Contains("Authentication required.", await browse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Empty(host.Activator.Activated);
        }
        finally
        {
            fixture.Handler.Release();
            fixture.Dispose();
        }
    }

    private static void AssertJsonSuccess(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Assert.False(body.Contains("<html", StringComparison.OrdinalIgnoreCase), "an HTML error page is not a homepage response");
        using var json = JsonDocument.Parse(body);
        Assert.True(json.RootElement.TryGetProperty("success", out _), "the response must use the documented JSON contract");
    }

    private static object? ReadUpdateHub(object controller)
        => typeof(SpotifyHomeFeedApiController)
            .GetField("_updateHub", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(controller);

    private static async Task<Host> StartAsync(
        SpotifyHomeFeedCacheLoadingTest.Fixture fixture,
        bool authenticated)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            ContentRootPath = fixture.DataRoot
        });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var hub = new SpotifyHomeFeedCacheLoadingTest.RecordingHubContext();

        builder.Services.AddSingleton<DeezSpoTag.Services.Settings.ISettingsService>(fixture.Settings);
        builder.Services.AddSingleton(fixture.CreateCollaborators());
        builder.Services.AddSingleton(fixture.Pathfinder);
        builder.Services.AddSingleton(fixture.BlobService);
        builder.Services.AddSingleton(fixture.PlatformAuth);
        builder.Services.AddSingleton(fixture.AuthStore);
        builder.Services.AddSingleton<ISpotifyUserContextAccessor>(fixture.User);
        builder.Services.AddSingleton<ILogger<SpotifyHomeFeedApiController>>(
            NullLogger<SpotifyHomeFeedApiController>.Instance);

        builder.Services.AddSignalR();
        builder.Services.AddSingleton<IHubContext<CrossDeviceSyncHub>>(hub);
        builder.Services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = AuthenticationScheme;
                options.DefaultAuthenticateScheme = AuthenticationScheme;
            })
            .AddScheme<TestAuthOptions, TestAuthHandler>(
                AuthenticationScheme,
                options => options.Authenticated = authenticated);
        builder.Services.AddAuthorization();

        // An action filter observes the instance MVC actually activated: it runs after the
        // framework created the controller, without replacing MVC's activation mechanism.
        var activated = new RecordingActionFilter();
        builder.Services.AddControllersWithViews(options => options.Filters.Add(activated))
            .AddApplicationPart(typeof(SpotifyHomeFeedApiController).Assembly);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new Host(app, new HttpClient { BaseAddress = new Uri(address) }, activated, hub);
    }

    private sealed class Host(
        WebApplication app,
        HttpClient client,
        RecordingActionFilter activated,
        IHubContext<CrossDeviceSyncHub> hub) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;
        public HttpClient Client { get; } = client;
        public RecordingActionFilter Activator { get; } = activated;
        public IHubContext<CrossDeviceSyncHub> Hub { get; } = hub;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private sealed class RecordingActionFilter : IActionFilter
    {
        public List<(object Controller, string Action, string? Template)> Activated { get; } = new();

        public void OnActionExecuting(ActionExecutingContext context)
        {
            if (context.Controller is SpotifyHomeFeedApiController &&
                context.ActionDescriptor is ControllerActionDescriptor action)
            {
                Activated.Add((context.Controller, action.ActionName,
                    action.AttributeRouteInfo?.Template));
            }
        }

        public void OnActionExecuted(ActionExecutedContext context)
        {
        }
    }

    private sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public bool Authenticated { get; set; }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<TestAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Options.Authenticated)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "home-feed-test") }, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class BrowseHandler(bool fail = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var payload = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            if (fail)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("provider down", Encoding.UTF8, "text/plain")
                };
            }

            var json = payload.Contains("browseAll", StringComparison.OrdinalIgnoreCase) ? BrowseJson : "{}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
