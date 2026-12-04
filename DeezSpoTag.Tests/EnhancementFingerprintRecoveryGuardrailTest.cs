using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class EnhancementFingerprintRecoveryGuardrailTest
{
    [Fact]
    public void EnhancementStage_KeepsFingerprintIntentAndBootstrapsShazam()
    {
        var service = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTagService.cs");
        var stages = ReadSource("DeezSpoTag.Web", "Services", "AutoTagService.EnrichmentStages.cs");
        var controller = ReadSource("DeezSpoTag.Web", "Controllers", "Api", "AutoTagApiController.cs");
        var workflows = ReadSource("DeezSpoTag.Web", "Services", "AutoTagService.EnhancementWorkflows.cs");

        Assert.Contains("EnhancementForceFingerprintKey", service, StringComparison.Ordinal);
        Assert.Contains("keys.Add(AutoTagLiterals.EnhancementForceFingerprintKey)", service, StringComparison.Ordinal);
        Assert.Contains("ConfigureShazamFingerprintBootstrap(stageRoot)", service, StringComparison.Ordinal);
        Assert.Contains("configNode[AutoTagLiterals.EnhancementForceFingerprintKey] = request.ForceFingerprint", controller, StringComparison.Ordinal);
        Assert.Contains("root[AutoTagLiterals.EnhancementUntrustedTargetsKey] = true", workflows, StringComparison.Ordinal);
        Assert.Contains("[\"id_first\"] = false", stages, StringComparison.Ordinal);
    }

    [Fact]
    public void UntrustedFiles_SkipIdFirstAndOriginalTagValidation()
    {
        var runner = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");
        var matcher = ReadSource("DeezSpoTag.Web", "Services", "AutoTag", "ShazamMatcher.cs");

        Assert.Contains("if (shazamConfig.IdFirst && identityIsTrusted)", runner, StringComparison.Ordinal);
        Assert.Contains("HasUsableMatchIdentity", runner, StringComparison.Ordinal);
        Assert.Contains("treatSourceAsUntrusted: !HasTrustworthyEmbeddedIdentity(validationInfo, context.File)", runner, StringComparison.Ordinal);
        Assert.Contains("trustSourceIdentity: identityIsTrusted", runner, StringComparison.Ordinal);
        Assert.Contains("IsTrustedSourceIdentity", runner, StringComparison.Ordinal);
        Assert.Contains("TrackIdentityTrust.IsUntrustedIdentity", runner, StringComparison.Ordinal);
        Assert.Contains("bool trustSourceIdentity = true", matcher, StringComparison.Ordinal);
        Assert.Contains("if (trustSourceIdentity && titleSimilarity < minTitleSimilarity)", matcher, StringComparison.Ordinal);
        Assert.DoesNotContain("if (shazamConfig.IdFirst)\n        {", runner, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FingerprintRecoveryUsesCandidateWithoutValidatingCorruptSourceIdentity()
    {
        var matcher = CreateMatcher();
        var matching = new AutoTagMatchingConfig { Strictness = 0.7d };
        var config = new ShazamMatchConfig();
        var candidate = new ShazamRecognitionInfo
        {
            TrackId = "6021058", Title = "Recovered Song", Artist = "Recovered Artist",
            Artists = ["Recovered Artist"], Isrc = "USAAA2600001", DurationMs = 190000
        };

        var corruptSource = new AutoTagAudioInfo
        {
            Title = "Corrupt Identity", Artist = "", Artists = [], Isrc = null, DurationSeconds = 190
        };
        var recovered = await matcher.MatchAsync("track.flac", corruptSource, matching, config,
            new Dictionary<string, ShazamRecognitionInfo?> { ["track.flac"] = candidate },
            CancellationToken.None, trustSourceIdentity: false);
        Assert.NotNull(recovered);
        Assert.Equal("Recovered Song", recovered!.Track.Title);
        Assert.Equal("Corrupt Identity", corruptSource.Title);
        Assert.Null(corruptSource.Isrc);

        var trustedSource = new AutoTagAudioInfo
        {
            Title = "Mama Said Knock You Out", Artist = "LL COOL J", Artists = ["LL COOL J"],
            Isrc = "FR5R00907805", DurationSeconds = 190
        };
        var differentIsrc = new ShazamRecognitionInfo
        {
            Title = trustedSource.Title, Artist = trustedSource.Artist, Artists = trustedSource.Artists,
            Isrc = "USDJ29000008", DurationMs = 190000
        };
        var alternateVersion = new ShazamRecognitionInfo
        {
            Title = trustedSource.Title + " (Live)", Artist = trustedSource.Artist, Artists = trustedSource.Artists,
            Isrc = trustedSource.Isrc, DurationMs = 190000
        };
        foreach (var rejected in new[] { differentIsrc, alternateVersion })
        {
            var match = await matcher.MatchAsync("trusted.flac", trustedSource, matching, config,
                new Dictionary<string, ShazamRecognitionInfo?> { ["trusted.flac"] = rejected },
                CancellationToken.None, trustSourceIdentity: true);
            Assert.Null(match);
        }
        Assert.Equal("FR5R00907805", trustedSource.Isrc);
    }

    private static ShazamMatcher CreateMatcher()
    {
        var service = (ShazamRecognitionService)RuntimeHelpers.GetUninitializedObject(typeof(ShazamRecognitionService));
        typeof(ShazamRecognitionService)
            .GetMethod("RecordRuntimeProbeResult", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(service, [true, false, null, DateTimeOffset.UtcNow]);
        return new ShazamMatcher(service, NullLogger<ShazamMatcher>.Instance);
    }

    [Fact]
    public void EnhancementUi_ExposesRecognitionRadiosAndSendsForceFingerprint()
    {
        var view = ReadSource("DeezSpoTag.Web", "Views", "AutoTag", "Index.cshtml");
        var script = ReadSource("DeezSpoTag.Web", "wwwroot", "js", "autotag.js");

        Assert.Contains("name=\"enhancementRecognitionMethod\" value=\"id-first\"", view, StringComparison.Ordinal);
        Assert.Contains("name=\"enhancementRecognitionMethod\" value=\"fingerprint\"", view, StringComparison.Ordinal);
        Assert.Contains("request.forceFingerprint", script, StringComparison.Ordinal);
        Assert.Contains("gapFilling.forceFingerprint", script, StringComparison.Ordinal);
        Assert.Contains("Files with corrupt or missing identity always fingerprint", view, StringComparison.Ordinal);
    }

    private static string ReadSource(params string[] relativeParts)
    {
        var repoRoot = ResolveRepoRoot();
        var path = Path.Join(repoRoot, Path.Join(relativeParts));
        Assert.True(File.Exists(path), $"Missing source: {path}");
        return File.ReadAllText(path);
    }

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Join(current.FullName, "Directory.Build.props")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Unable to locate repository root from test output path.");
    }
}
