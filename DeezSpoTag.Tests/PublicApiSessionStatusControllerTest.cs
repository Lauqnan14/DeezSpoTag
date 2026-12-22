using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Controller-level evidence for the three public-session GET endpoints: exact payload fields,
/// no credential leakage, and unchanged authorization/antiforgery declarations.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class PublicApiSessionStatusControllerTest : IDisposable
{
    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private readonly string _root;
    private readonly string? _previousDataRoot;
    private static readonly DateTimeOffset Expires = DateTimeOffset.Parse("2099-01-02T03:04:05Z");
    private static readonly DateTimeOffset Checked = DateTimeOffset.Parse("2026-12-03T05:00:00Z");

    public PublicApiSessionStatusControllerTest()
    {
        EnvironmentGate.Wait();
        _root = Path.Join(Path.GetTempPath(), "deezspotag-session-controller-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataRoot);
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        EnvironmentGate.Release();
    }

    [Fact]
    public async Task AmazonPublicSession_ExposesStatusWithoutAnyGrantMaterial()
    {
        var controller = new AmazonDownloadApiController(
            Services(), new AmazonStub(Status()), NullLogger<AmazonDownloadApiController>.Instance);
        await AssertPayloadAsync(controller.GetPublicSession(CancellationToken.None), "Amazon");
    }

    [Fact]
    public async Task QobuzPublicSession_ExposesStatusWithoutAnyGrantMaterial()
    {
        var controller = new QobuzDownloadApiController(
            Services(), new QobuzStub(Status()), NullLogger<QobuzDownloadApiController>.Instance);
        await AssertPayloadAsync(controller.GetPublicSession(CancellationToken.None), "Qobuz");
    }

    [Fact]
    public async Task TidalPublicSession_ExposesStatusWithoutAnyGrantMaterial()
    {
        var coordinator = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
        await coordinator.RegisterScopeAsync(
            new PublicApiDefinitionCatalog().Get("tidal").ToZarzOptions(), CancellationToken.None);
        var issued = await coordinator.EnsureSessionAsync("tidal", (_, _) => Task.FromResult(
            new ZarzSessionBootstrapResult(
                new ZarzSignedSession
                {
                    InstallId = "install-fixture",
                    SessionId = "session-fixture",
                    SessionSecret = "secret-fixture",
                    ExpiresAt = Expires
                }, null)), CancellationToken.None);
        var tidal = new TidalDownloadService(NullLogger<TidalDownloadService>.Instance, null!, null!, coordinator);
        var controller = new TidalDownloadApiController(
            Services(), tidal, NullLogger<TidalDownloadApiController>.Instance);

        var status = await controller.GetPublicSession(CancellationToken.None);
        var root = Serialize(status);
        Assert.True(root.GetProperty("authenticated").GetBoolean());
        Assert.Equal("verified", root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("gatewayConfirmedAtUtc").GetDateTimeOffset()
            > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("downloadEntitlementConfirmedAtUtc").ValueKind);
        Assert.Equal(Expires, root.GetProperty("expiresAtUtc").GetDateTimeOffset());
        Assert.True(root.GetProperty("checkedAtUtc").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));
        AssertNoSecrets(root);

        await coordinator.ConfirmDownloadEntitlementAsync("tidal", issued, CancellationToken.None);
        var confirmed = Serialize(await controller.GetPublicSession(CancellationToken.None));
        Assert.True(confirmed.GetProperty("gatewayConfirmedAtUtc").GetDateTimeOffset()
            > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.True(confirmed.GetProperty("downloadEntitlementConfirmedAtUtc").GetDateTimeOffset()
            > DateTimeOffset.UtcNow.AddMinutes(-1));
        AssertNoSecrets(confirmed);
    }

    [Fact]
    public async Task DeezerPublicSession_ExposesStatusWithoutAnyGrantMaterial()
    {
        var collaborators = new DeezerDownloadCollaborators(
            null!, null!, null!, null!, null!, null!, Services().ServiceProvider, new DeezerStub(Status()));
        var controller = new DeezerDownloadApiController(
            NullLogger<DeezerDownloadApiController>.Instance, null!, null!, collaborators);
        await AssertPayloadAsync(controller.GetPublicSession(CancellationToken.None), "Deezer");
    }

    [Fact]
    public async Task AllThreeRoutes_KeepAuthorizationAndAntiforgeryDeclarations()
    {
        foreach (var type in new[]
                 {
                     typeof(AmazonDownloadApiController),
                     typeof(QobuzDownloadApiController),
                     typeof(TidalDownloadApiController),
                     typeof(DeezerDownloadApiController)
                 })
        {
            Assert.Contains(type.GetCustomAttributes<AuthorizeAttribute>(inherit: true), _ => true);
            Assert.Contains(type.GetCustomAttributes<AutoValidateAntiforgeryTokenAttribute>(inherit: true), _ => true);
            Assert.Empty(type.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
            var get = type.GetMethod("GetPublicSession");
            Assert.NotNull(get);
            Assert.Empty(get!.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
        }
        await Task.CompletedTask;
    }

    private static ZarzSessionStatus Status()
        => new(true, "verified", Expires, Checked, Checked, Checked);

    private static DownloadControllerServices Services()
        => new(null!, null!, null!, null!, null!, null!, null!, null!);

    private static async Task AssertPayloadAsync(Task<IActionResult> action, string provider)
    {
        var result = await action;
        var root = Serialize(result);
        Assert.True(root.GetProperty("authenticated").GetBoolean());
        Assert.Equal("verified", root.GetProperty("status").GetString());
        Assert.Equal(Expires, root.GetProperty("expiresAtUtc").GetDateTimeOffset());
        Assert.Equal(Checked, root.GetProperty("checkedAtUtc").GetDateTimeOffset());
        Assert.Equal(Checked, root.GetProperty("downloadEntitlementConfirmedAtUtc").GetDateTimeOffset());
        Assert.Equal(Checked, root.GetProperty("gatewayConfirmedAtUtc").GetDateTimeOffset());
        Assert.Equal(6, root.EnumerateObject().Count());
        AssertNoSecrets(root);
        Assert.False(string.IsNullOrWhiteSpace(provider));
    }

    private static JsonElement Serialize(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = JsonSerializer.Serialize(ok.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static void AssertNoSecrets(JsonElement root)
    {
        var serialized = root.GetRawText();
        foreach (var forbidden in new[]
                 {
                     "secret", "grant", "install", "sessionId", "session_id", "cookie", "token", "verificationUrl"
                 })
        {
            Assert.DoesNotContain(forbidden, serialized, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class DeezerStub(ZarzSessionStatus status) : IDeezerPublicDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(status);

        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<bool> IsEligibleAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(string trackId, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string> AcquireToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class AmazonStub(ZarzSessionStatus status) : IAmazonDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(status);

        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<string> DownloadAsync(AmazonDownloadRequest request, bool embedMaxQualityCover,
            DeezSpoTag.Core.Models.Settings.TagSettings? tagSettings, Func<double, double, Task>? progressCallback,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class QobuzStub(ZarzSessionStatus status) : IQobuzDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(status);

        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<QobuzQualityResolution?> ResolveQualityAsync(long trackId, string qualityCode, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
