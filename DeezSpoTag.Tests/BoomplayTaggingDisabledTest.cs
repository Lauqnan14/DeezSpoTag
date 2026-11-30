using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Boomplay's tagging APIs are disabled because the provider cannot currently supply
/// usable metadata. The implementation is kept intact so re-enabling is a flag flip;
/// these tests pin that no tagging surface advertises or executes Boomplay while the
/// non-tagging Boomplay features remain untouched.
/// </summary>
public sealed class BoomplayTaggingDisabledTest
{
    [Fact]
    public void FeatureSwitch_IsOff()
    {
        Assert.False(BoomplayAutoTagFeature.Enabled);
    }

    [Fact]
    public void AutoTagPlatformRegistration_IsGatedByFeatureSwitch()
    {
        var program = ReadRepoFile("DeezSpoTag.Web", "Program.cs");
        const string marker = "if (DeezSpoTag.Web.Services.AutoTag.BoomplayAutoTagFeature.Enabled)";
        const string registration = "services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.BoomplayPlatform>();";

        var markerIndex = program.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, "BoomplayPlatform must be registered behind the feature switch.");

        var registrationIndex = program.IndexOf(registration, StringComparison.Ordinal);
        Assert.True(registrationIndex > markerIndex, "The gated registration must exist.");
        Assert.Equal(1, CountOccurrences(program, registration));

        var blockEnd = program.IndexOf('}', registrationIndex);
        Assert.True(blockEnd > registrationIndex);
        Assert.Contains(registration, program[markerIndex..(blockEnd + 1)], StringComparison.Ordinal);
    }

    [Fact]
    public void TaggingSurfaces_DoNotAdvertiseBoomplay()
    {
        Assert.DoesNotContain("boomplay", ReadRepoFile("DeezSpoTag.Web", "wwwroot", "js", "autotag.js"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("boomplay", ReadRepoFile("DeezSpoTag.Web", "wwwroot", "js", "quicktag.js"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("boomplay", ReadRepoFile("DeezSpoTag.Web", "Views", "AutoTag", "QuickTag.cshtml"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task QuickTag_BoomplaySourceIsRefused()
    {
        var service = new QuickTagTagSourceService(null!, null!, null!, null!, null!, null!, null!);

        var result = await service.SearchAsync(
            new QuickTagTagSourceSearchRequest { Provider = "boomplay", Query = "Calm Down" },
            CancellationToken.None);

        Assert.False(result.Supported);
        Assert.Contains("disabled", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Runner_BoomplayMatchIsSkippedBeforeCallingAnyMatcher()
    {
        var runner = (LocalAutoTagRunner)RuntimeHelpers.GetUninitializedObject(typeof(LocalAutoTagRunner));
        var method = typeof(LocalAutoTagRunner).GetMethod(
            "MatchPlatformAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Null info/context would throw immediately if the disabled-platform guard
        // had not returned first, so a null result proves no provider call happened.
        var task = (Task<AutoTagMatchResult?>)method.Invoke(
            runner,
            new object?[] { "boomplay", null, null, CancellationToken.None })!;

        Assert.Null(await task);
    }

    [Fact]
    public async Task Runner_StoredBoomplayMatchIsSkippedBeforeReadingPlan()
    {
        var runner = (LocalAutoTagRunner)RuntimeHelpers.GetUninitializedObject(typeof(LocalAutoTagRunner));
        var contextType = typeof(LocalAutoTagRunner).GetNestedType("AutoTagFileRunContext", BindingFlags.NonPublic)!;
        var context = Activator.CreateInstance(contextType, nonPublic: true)!;
        contextType.GetProperty("Platform")!.SetValue(context, "boomplay");
        var logs = new List<string>();
        contextType.GetProperty("LogCallback")!.SetValue(context, (Action<string>)logs.Add);

        var method = typeof(LocalAutoTagRunner).GetMethod(
            "ResolvePlatformMatchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task<AutoTagMatchResult?>)method.Invoke(runner, new object?[] { context, null })!;

        Assert.Null(await task);
        Assert.Equal("disabled", contextType.GetProperty("MatchFailureOutcome")!.GetValue(context));
        Assert.Contains(logs, line => line.Contains("disabled", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ImplementationIsKeptForReEnablingAndNonTaggingFeaturesRemain()
    {
        Assert.NotNull(typeof(BoomplayPlatform));
        Assert.NotNull(typeof(BoomplayMatcher));
        Assert.NotNull(typeof(BoomplayConfig));

        var registryController = ReadRepoFile("DeezSpoTag.Web", "Controllers", "Api", "PlatformRegistryApiController.cs");
        Assert.Contains("boomplay-login", registryController, StringComparison.Ordinal);
        Assert.Contains("AddMissingLoginPlatforms", registryController, StringComparison.Ordinal);

        var watchlist = ReadRepoFile("DeezSpoTag.Web", "Services", "WatchlistEngine.cs");
        Assert.Contains("boomplay", watchlist, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = source.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = source.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static string ReadRepoFile(params string[] segments)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null && !Directory.Exists(Path.Combine(current.FullName, "DeezSpoTag.Web")))
        {
            current = current.Parent;
        }

        var root = current?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        var parts = new string[segments.Length + 1];
        parts[0] = root;
        Array.Copy(segments, 0, parts, 1, segments.Length);
        return File.ReadAllText(Path.Combine(parts));
    }
}
