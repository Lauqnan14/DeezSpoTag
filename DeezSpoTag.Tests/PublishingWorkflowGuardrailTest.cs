using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Text.Json;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class PublishingWorkflowGuardrailTest
{
    [Fact]
    public void ReadmeBadges_UseLiveProjectMetricsAndConsistentStyle()
    {
        var readme = File.ReadAllText(Path.Join(ResolveSrcRoot(), "README.md"));
        var badges = System.Text.RegularExpressions.Regex.Matches(readme,
                "<img src=\"(https://[^\"]+)\" alt=\"([^\"]+)\"")
            .Cast<System.Text.RegularExpressions.Match>().ToList();
        Assert.NotEmpty(badges);
        foreach (var badge in badges)
        {
            var url = new Uri(badge.Groups[1].Value);
            if (url.Host == "img.shields.io")
                Assert.Contains("style=flat", url.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("style=for-the-badge", url.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("/endpoint", url.AbsolutePath, StringComparison.Ordinal);
        }
        var release = new Uri(Assert.Single(badges, item => item.Groups[2].Value == "Release").Groups[1].Value);
        Assert.Equal("/github/v/release/Lauqnan14/DeezSpoTag", release.AbsolutePath);
        Assert.Contains("include_prereleases", release.Query, StringComparison.Ordinal);
        var build = new Uri(Assert.Single(badges, item => item.Groups[2].Value == "Build").Groups[1].Value);
        Assert.Equal("/github/actions/workflow/status/Lauqnan14/DeezSpoTag/docker-publish.yml", build.AbsolutePath);
        Assert.Contains("branch=main", build.Query, StringComparison.Ordinal);
        var size = new Uri(Assert.Single(badges, item => item.Groups[2].Value == "Image size").Groups[1].Value);
        Assert.Equal("ghcr-badge.egpl.dev", size.Host);
        Assert.Equal("/lauqnan14/deezspotag/size", size.AbsolutePath);
        Assert.Contains("tag=prerelease", size.Query, StringComparison.Ordinal);
        var pulls = new Uri(Assert.Single(badges, item => item.Groups[2].Value == "Image pulls").Groups[1].Value);
        Assert.Equal("/badge/dynamic/json", pulls.AbsolutePath);
        var decodedQuery = Uri.UnescapeDataString(pulls.Query);
        Assert.Contains("url=https://ghcr-badge.elias.eu.org/api/Lauqnan14/DeezSpoTag/deezspotag", decodedQuery, StringComparison.Ordinal);
        Assert.Contains("query=$.downloadCount", decodedQuery, StringComparison.Ordinal);
        Assert.DoesNotContain(badges, item => item.Groups[2].Value.Contains("Stars", StringComparison.Ordinal));
        Assert.DoesNotContain("clone-badge.json", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_DescribesFourMornyePublicApisAndNoAppleWrapper()
    {
        // The catalog exposes four Mornye/Zarz public APIs (amazon, qobuz, tidal, deezer),
        // and Apple sign-in runs in-process: there is no external Apple wrapper component
        // or APPLE_WRAPPER_* configuration to document.
        var readme = File.ReadAllText(Path.Join(ResolveSrcRoot(), "README.md"));
        Assert.Contains("four public download APIs", readme, StringComparison.Ordinal);
        Assert.Contains("- Deezer", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("three public download APIs", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("`Wrapper Login`", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("APPLE_WRAPPER_DATA_PATH", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("APPLE_WRAPPER_SESSION_PATH", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("DEEZSPOTAG_APPLE_WRAPPER_CONTROL_MODE", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("apple-wrapper", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void VibeWorkerSmoke_UsesAudioLongEnoughForMaestAndRetainsModelAssertions()
    {
        var smoke = File.ReadAllText(Path.Join(ResolveSrcRoot(), "scripts", "docker-parity-smoke.sh"));
        Assert.Contains("sine=frequency=440:sample_rate=44100:duration=35", smoke, StringComparison.Ordinal);
        Assert.Contains("response.get(\"GenreModel\") != \"discogs519-maest-30s-pw-519l\"", smoke, StringComparison.Ordinal);
        Assert.Contains("first_evidence.get(\"model\") != \"discogs519-maest-30s-pw-519l\"", smoke, StringComparison.Ordinal);
        Assert.Contains("stderr: {completed.stderr[-2000:]}", smoke, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("guardrails.yml", "name: Run guardrails")]
    [InlineData("docker-publish.yml", "name: Run full guardrails")]
    public void GuardrailJobs_InstallPinnedNumpyBeforeTests(string fileName, string testStep)
    {
        var workflow = File.ReadAllText(Path.Join(ResolveSrcRoot(), ".github", "workflows", fileName));
        var installIndex = workflow.IndexOf("name: Install Vibe test dependency", StringComparison.Ordinal);
        Assert.True(installIndex >= 0 && installIndex < workflow.IndexOf(testStep, StringComparison.Ordinal));
        Assert.Contains("uses: actions/setup-python@v5", workflow, StringComparison.Ordinal);
        Assert.Contains("python3 -m pip install --requirement <(sed -n '/^numpy==/p' scripts/vibe-runtime-requirements.txt)", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerRelease_RequiresSuccessfulImagePublication()
    {
        var workflow = File.ReadAllText(Path.Join(ResolveSrcRoot(), ".github", "workflows", "docker-publish.yml"));
        var release = workflow[workflow.IndexOf("  release:", StringComparison.Ordinal)..];
        var condition = release.Split('\n').First(line => line.TrimStart().StartsWith("if:", StringComparison.Ordinal));
        Assert.Contains("needs.publish.result == 'success'", condition, StringComparison.Ordinal);
    }

    [Fact]
    public void VibeRuntime_UsesOneExactDependencyLock()
    {
        var root = ResolveSrcRoot();
        var requirements = File.ReadAllLines(Path.Join(root, "scripts", "vibe-runtime-requirements.txt"));
        var dockerfile = File.ReadAllText(Path.Join(root, "Dockerfile"));
        var localSetup = File.ReadAllText(Path.Join(root, "scripts", "setup-vibe-analysis-local.sh"));

        Assert.NotEmpty(requirements);
        Assert.All(requirements, line =>
        {
            Assert.Matches("^[A-Za-z0-9_.-]+==[^=\\s]+$", line);
            Assert.DoesNotContain(">=", line, StringComparison.Ordinal);
        });
        Assert.Contains(requirements, line => line.StartsWith("essentia-tensorflow==", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(requirements, line => line.StartsWith("numpy==", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(requirements, line => line.StartsWith("PyYAML==", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(requirements, line => line.StartsWith("six==", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--requirement /app/scripts/vibe-runtime-requirements.txt", dockerfile, StringComparison.Ordinal);
        Assert.Contains("--requirement \"$ROOT_DIR/scripts/vibe-runtime-requirements.txt\"", localSetup, StringComparison.Ordinal);
        Assert.DoesNotContain("numpy>=", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("ESSENTIA_TF_PACKAGE", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("pip install --upgrade", localSetup, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerRuntime_UsesPinnedBaseImagesWithoutUnrestrictedUpgrade()
    {
        var dockerfile = File.ReadAllText(Path.Join(ResolveSrcRoot(), "Dockerfile"));

        Assert.DoesNotContain("apt-get upgrade", dockerfile, StringComparison.Ordinal);
        Assert.Matches("FROM mcr\\.microsoft\\.com/dotnet/sdk:[^\\s]+@sha256:[0-9a-f]{64} AS build", dockerfile);
        Assert.Matches("FROM docker:cli@sha256:[0-9a-f]{64} AS docker-cli", dockerfile);
        Assert.DoesNotContain("apple-wrapper-build", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("Tools/AppleMusicWrapper", dockerfile, StringComparison.Ordinal);
        Assert.Matches("FROM mcr\\.microsoft\\.com/dotnet/aspnet:[^\\s]+@sha256:[0-9a-f]{64} AS runtime", dockerfile);
    }

    [Fact]
    public void VibeModels_AreChecksumVerifiedAndCacheKeyTracksManifest()
    {
        var root = ResolveSrcRoot();
        var fetchScript = File.ReadAllText(Path.Join(root, "scripts", "fetch-vibe-models.sh"));
        var workflow = File.ReadAllText(Path.Join(root, ".github", "workflows", "docker-publish.yml"));
        var parity = File.ReadAllText(Path.Join(root, "scripts", "docker-parity-smoke.sh"));
        var downloads = fetchScript.Split('\n').Where(line => line.StartsWith("download \"", StringComparison.Ordinal)).ToArray();

        Assert.NotEmpty(downloads);
        Assert.All(downloads, line => Assert.Matches("^download \"[^\"]+\" \"https://[^\"]+\" \"[0-9a-f]{64}\"$", line));
        Assert.Contains("sha256sum -c", fetchScript, StringComparison.Ordinal);
        Assert.Contains("Cached model checksum mismatch", fetchScript, StringComparison.Ordinal);
        Assert.Contains("hashFiles('scripts/fetch-vibe-models.sh')", workflow, StringComparison.Ordinal);
        Assert.Contains("Vibe model manifest SHA-256", parity, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerPublish_PushesTheParityTestedAppImageWithoutRebuilding()
    {
        var root = ResolveSrcRoot();
        var workflow = File.ReadAllText(Path.Join(root, ".github", "workflows", "docker-publish.yml"));
        var parity = File.ReadAllText(Path.Join(root, "scripts", "docker-parity-smoke.sh"));
        var analyzer = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "Tools", "vibe_analyzer.py"));

        Assert.Contains("name: Push parity-tested app image", workflow, StringComparison.Ordinal);
        Assert.Contains("id: push_tested_app", workflow, StringComparison.Ordinal);
        Assert.Contains("tested_digest", workflow, StringComparison.Ordinal);
        Assert.Contains("Published digest matches parity-tested digest", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("deezspotag-apple-wrapper", workflow, StringComparison.Ordinal);
        Assert.Contains("name: Run published app parity smoke audit", workflow, StringComparison.Ordinal);
        Assert.Contains("docker pull --platform \"$platform\" \"$ref\"", workflow, StringComparison.Ordinal);
        Assert.Contains("docker image inspect \"$ref\" --format '{{.Os}}/{{.Architecture}}'", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("grep -q \"$platform\" <<< \"$inspect_output\"", workflow, StringComparison.Ordinal);
        Assert.Contains("response.get(\"AnalysisVersion\") != \"musicnn-1\"", parity, StringComparison.Ordinal);
        Assert.Contains("response.get(\"GenreModel\") != \"discogs519-maest-30s-pw-519l\"", parity, StringComparison.Ordinal);
        Assert.Contains("EssentiaGenreEvidence", parity, StringComparison.Ordinal);
        Assert.Contains("\"AnalysisVersion\": \"musicnn-1\"", analyzer, StringComparison.Ordinal);
        Assert.Contains("\"EssentiaGenreEvidence\"", analyzer, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerPublish_InstallsHostFfmpegForAppParityFixtures()
    {
        var root = ResolveSrcRoot();
        var workflow = File.ReadAllText(Path.Join(root, ".github", "workflows", "docker-publish.yml"));

        Assert.Contains("name: Install app parity audit dependencies", workflow, StringComparison.Ordinal);
        Assert.Contains("if: matrix.image_name == 'deezspotag'", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "sudo apt-get update && sudo apt-get install -y --no-install-recommends ffmpeg",
            workflow,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DockerPublish_RequiresFullGuardrailsBeforeVersioningAndPublishing()
    {
        var root = ResolveSrcRoot();
        var workflow = File.ReadAllText(Path.Join(root, ".github", "workflows", "docker-publish.yml"));

        Assert.Contains("validate:\n", workflow, StringComparison.Ordinal);
        Assert.Contains("GUARDRAILS_MODE=full ./scripts/guardrails.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("needs: [validate, change-scope]", workflow, StringComparison.Ordinal);
        Assert.Contains("needs: [validate, release-context, change-scope, bump-version]", workflow, StringComparison.Ordinal);
        Assert.Contains("needs.validate.result == 'success'", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void GuardrailChangedMode_IncludesUnpublishedWorkingTreeChanges()
    {
        var script = File.ReadAllText(Path.Join(ResolveSrcRoot(), "scripts", "guardrails.sh"));

        Assert.Contains("git diff --name-only", script, StringComparison.Ordinal);
        Assert.Contains("git diff --cached --name-only", script, StringComparison.Ordinal);
        Assert.Contains("git ls-files --others --exclude-standard", script, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerPublish_RecordsAndAggregatesPublishedContainerDigests()
    {
        var root = ResolveSrcRoot();
        var workflow = File.ReadAllText(Path.Join(root, ".github", "workflows", "docker-publish.yml"));

        // Per-image artifacts are uploaded only after the published-image/platform/runtime checks.
        var writeIndex = workflow.IndexOf("name: Write container digest reference", StringComparison.Ordinal);
        Assert.True(writeIndex > workflow.IndexOf("Published digest matches parity-tested digest", StringComparison.Ordinal),
            "Digest reference must be recorded after the tested/published digest verification.");
        Assert.True(writeIndex > workflow.IndexOf("name: Run published app parity smoke audit", StringComparison.Ordinal),
            "Digest reference must be recorded after the published parity audit.");
        Assert.True(writeIndex > workflow.IndexOf("Verify published manifest platforms", StringComparison.Ordinal),
            "Digest reference must be recorded after the platform verification.");
        Assert.Contains("name: Upload container digest artifact", workflow, StringComparison.Ordinal);
        Assert.Contains("uses: actions/upload-artifact@v4", workflow, StringComparison.Ordinal);
        Assert.Contains("container-digest-${{ matrix.image_name }}", workflow, StringComparison.Ordinal);
        Assert.Contains("tested_digest", workflow, StringComparison.Ordinal);
        // The digest artifact write/upload is conditioned on the image selection.
        Assert.Contains("if: steps.image_scope.outputs.publish == 'true'\n        shell: bash\n        run: |\n          set -euo pipefail\n          owner=", workflow, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", workflow, StringComparison.Ordinal);
        // Immutable published references only.
        Assert.Contains("^sha256:[0-9a-f]{64}$", workflow, StringComparison.Ordinal);
        Assert.Contains("@${digest}", workflow, StringComparison.Ordinal);
        // Selected image scope is computed and reused for verification.
        Assert.Contains("selected_images", workflow, StringComparison.Ordinal);
        Assert.Contains("needs.change-scope.outputs.selected_images", workflow, StringComparison.Ordinal);
        // Release job aggregates the same run's per-image artifacts (no explicit run id override).
        var downloadIndex = workflow.IndexOf("name: Download published digest artifacts", StringComparison.Ordinal);
        Assert.True(downloadIndex > writeIndex, "Release job must download the artifacts the publish job uploaded.");
        Assert.Contains("uses: actions/download-artifact@v4", workflow, StringComparison.Ordinal);
        Assert.Contains("pattern: container-digest-*", workflow, StringComparison.Ordinal);
        Assert.Contains("merge-multiple: true", workflow, StringComparison.Ordinal);
        // Notes inclusion: digest section is appended before both create and update paths.
        var digestNotesIndex = workflow.IndexOf("## Container Digests", StringComparison.Ordinal);
        Assert.True(digestNotesIndex > downloadIndex, "Digest notes must be built after artifact download.");
        var updateIndex = workflow.IndexOf("--raw-field body=\"${notes}\"", StringComparison.Ordinal);
        var createIndex = workflow.IndexOf("gh release create", StringComparison.Ordinal);
        Assert.True(digestNotesIndex > 0 && digestNotesIndex < updateIndex, "Digest notes must be appended before the update path.");
        Assert.True(digestNotesIndex < createIndex, "Digest notes must be appended before the create path.");
        // Skipped scopes: no digest and no artifact required — the expected set comes from selected_images
        // and a missing artifact for a selected image is a hard failure.
        Assert.Contains("expected_images[", workflow, StringComparison.Ordinal);
        Assert.Contains("Missing digest artifact for selected image", workflow, StringComparison.Ordinal);
        Assert.Contains("Digest artifact for non-selected image", workflow, StringComparison.Ordinal);
        // Digest format is validated before admission to the notes.
        Assert.Contains("@sha256:[0-9a-f]{64}$", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotCoordinatorChange_SelectsOnlySnapshotAndProgressTests()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Web/Services/PlaylistPlatformSnapshotCoordinator.cs", "// measurement change");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("PlaylistPlatformSnapshotTest", fixture.Calls[1]);
        Assert.Contains("WatchlistPlatformProgressTest", fixture.Calls[1]);
        Assert.DoesNotContain("AutoTag", fixture.Calls[1]);
        Assert.DoesNotContain("PlaylistSync", fixture.Calls[1]);
    }

    [Fact]
    public async Task ChangedTest_SelectsOnlyItsClassAndBuildsAndRunsOnce()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Tests/ExampleTest.cs", "public class ExampleTest { }");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.StartsWith("build DeezSpoTag.Tests/", fixture.Calls[0]);
        Assert.Contains("--filter FullyQualifiedName~DeezSpoTag.Tests.ExampleTest.", fixture.Calls[1]);
        Assert.Contains("--no-build --no-restore", fixture.Calls[1]);
        Assert.DoesNotContain("QobuzQueueEndToEndTest", fixture.Calls[1]);
    }

    [Fact]
    public async Task RelatedSourceChanges_CombineMappedSuitesInOneInvocation()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Web/Services/AmazonMusicMetadataService.cs", "// changed");
        await fixture.CommitFileAsync("DeezSpoTag.Services/Download/Queue/VerificationRetryService.cs", "// changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("AmazonMusicMetadataApiGuardrailTest", fixture.Calls[1]);
        Assert.Contains("VerificationRetryServiceTest", fixture.Calls[1]);
    }

    [Fact]
    public async Task VersionProperties_SelectVersionAndPublishingChecks()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("Directory.Build.props", "<Project><PropertyGroup><VersionRevision>7</VersionRevision></PropertyGroup></Project>");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.AppVersionChannelTest.", fixture.Calls[1]);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.PublishingWorkflowGuardrailTest.", fixture.Calls[1]);
        Assert.DoesNotContain("AutoTag", fixture.Calls[1]);
    }

    [Theory]
    [InlineData("DeezSpoTag.Web/Services/ShazamDiscoveryService.cs")]
    [InlineData("DeezSpoTag.Web/Services/ShazamRecognitionService.cs")]
    [InlineData("DeezSpoTag.Web/Tools/shazam_port/recognize.py")]
    [InlineData("DeezSpoTag.Web/wwwroot/js/shazam-listen.js")]
    public async Task ShazamDetailsChangesSelectAcquisitionAndSharedIntegrationRegressions(string sourcePath)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        fixture.WriteFile("DeezSpoTag.Tests/ShazamSongDetailsTest.cs", "public class ShazamSongDetailsTest { }");
        fixture.WriteFile("DeezSpoTag.Tests/AutoTagSharedSongDetailsTest.cs", "public class AutoTagSharedSongDetailsTest { }");
        await fixture.CommitFileAsync(sourcePath, "// song details changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.ShazamSongDetailsTest.", fixture.Calls[1]);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.AutoTagSharedSongDetailsTest.", fixture.Calls[1]);
    }

    [Theory]
    [InlineData("DeezSpoTag.Web/Services/Audiomack/AudiomackTaxonomy.cs")]
    [InlineData("DeezSpoTag.Web/Services/AutoTag/AudiomackMatcher.cs")]
    [InlineData("DeezSpoTag.Web/Services/Audiomack/AudiomackApiClient.cs")]
    public async Task AudiomackMappingChanges_SelectMoodAndVibeRegressions(string sourcePath)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync(sourcePath, "// audiomack mood mapping changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var expected in new[]
                 {
                     "AudiomackPlatformTest", "AutoTagMoodLeakageTest", "VibeAudiomackPayloadTest",
                     "VibeAudiomackMatchingTest"
                 })
        {
            Assert.Contains($"FullyQualifiedName~DeezSpoTag.Tests.{expected}.", fixture.Calls[1]);
        }
    }

    [Theory]
    [InlineData("DeezSpoTag.Services/Download/Shared/ZarzSignedSessionCoordinator.cs")]
    [InlineData("DeezSpoTag.Services/Download/Shared/ZarzSessionClient.cs")]
    [InlineData("DeezSpoTag.Services/Download/Fallback/FallbackFailureClassifier.cs")]
    [InlineData("DeezSpoTag.Services/Download/Amazon/AmazonDownloadService.cs")]
    [InlineData("DeezSpoTag.Services/Download/Qobuz/QobuzDownloadService.cs")]
    [InlineData("DeezSpoTag.Services/Download/Tidal/TidalDownloadService.cs")]
    [InlineData("DeezSpoTag.Web/Services/ProviderHealthPayloadClassifier.cs")]
    [InlineData("DeezSpoTag.Web/Controllers/Api/AmazonDownloadApiController.cs")]
    public async Task ZarzParityMappingChanges_SelectSharedTransportRegressions(string sourcePath)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync(sourcePath, "// zarz parity mapping changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var expected in new[]
                 {
                     "ZarzPublicApiParityTest", "ZarzSignedSessionCoordinatorTest",
                     "ZarzSessionClientSharedTest", "ProviderIntegrationSurfaceTest"
                 })
        {
            Assert.Contains($"FullyQualifiedName~DeezSpoTag.Tests.{expected}.", fixture.Calls[1]);
        }
    }

    [Theory]
    [InlineData("DeezSpoTag.Core/Models/AudioFeaturesBase.cs")]
    [InlineData("DeezSpoTag.Core/Models/Settings/TagSettings.cs")]
    [InlineData("DeezSpoTag.Core/Models/Settings/UnifiedTagConfig.cs")]
    [InlineData("DeezSpoTag.Web/Services/DownloadTagSettingsConverter.cs")]
    public async Task SharedCreditContractsSelectTheRoleAndFileRegressions(string sourcePath)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        fixture.WriteFile("DeezSpoTag.Tests/AutoTagCreditRoleTest.cs", "public class AutoTagCreditRoleTest { }");
        fixture.WriteFile("DeezSpoTag.Tests/AutoTagCreditRoleFileRoundTripTest.cs", "public class AutoTagCreditRoleFileRoundTripTest { }");
        await fixture.CommitFileAsync(sourcePath, "// shared contract changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.AutoTagCreditRoleTest.", fixture.Calls[1]);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.AutoTagCreditRoleFileRoundTripTest.", fixture.Calls[1]);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.TaggingProfileCanonicalizerTest.", fixture.Calls[1]);
    }

    /// <summary>
    /// The Genre Intelligence candidate files have no test class named after them,
    /// so each needs an explicit affected-test mapping in scripts/guardrails.sh.
    /// This proves the mapping still resolves to real test selectors.
    /// </summary>
    [Theory]
    [InlineData("DeezSpoTag.Web/Services/DeferredHostedService.cs", new[] { "DeferredHostedServiceTest", "WatchlistRunCoordinatorHardeningTest", "WatchlistSettingsBehaviorTest", "MonitoredPlaylistPresentationGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Services/WatchlistRunCoordinator.cs", new[] { "DeferredHostedServiceTest", "WatchlistRunCoordinatorHardeningTest", "WatchlistSettingsBehaviorTest", "MonitoredPlaylistPresentationGuardrailTest" })]
    public async Task WorkerReliabilityCandidateFiles_SelectTheirMappedRegressions(string sourcePath, string[] expectedTests)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync(sourcePath, "// watchlist worker reliability candidate changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var expected in expectedTests)
        {
            Assert.Contains($"FullyQualifiedName~DeezSpoTag.Tests.{expected}.", fixture.Calls[1]);
        }
    }

    /// <summary>
    /// The non-DJ gap-closure candidate paths have no test class named after them, so each
    /// needs an explicit affected-test mapping in scripts/guardrails.sh. Every expected
    /// suite below exercises a real caller of the changed file (not a class-name smoke match).
    /// </summary>
    [Theory]
    [InlineData("DeezSpoTag.Integrations/Deezer/DeezerApiService.cs", new[] { "DeezerAuthenticationPathGuardrailTest", "DeezerLoginStatusBehaviorTest", "ApiControllerDeezerRecoveryTest", "DeezerFallbackBitrateParityTest", "EngineFallbackCoordinatorProviderFailureTest" })]
    [InlineData("DeezSpoTag.Integrations/Jellyfin/JellyfinPlaylistEntryDiff.cs", new[] { "JellyfinPlaylistBatchingTest", "PlatformPlaylistSyncTargetTest", "PlaylistSyncEngineTest" })]
    [InlineData("DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.Shazam.cs", new[] { "ShazamRecognitionReliabilityTest", "ShazamTrackIdentityTest", "PreTagAlbumOrganizationBoundaryTest", "AutoTagConsistencyLifecycleTest", "AutoTagServiceEligibilityTest" })]
    [InlineData("DeezSpoTag.Web/Services/AutoTagService.DiffSnapshots.cs", new[] { "AutoTagConsistencyLifecycleTest", "AutoTagServiceEligibilityTest" })]
    [InlineData("DeezSpoTag.Web/Services/QobuzMetadataResolver.cs", new[] { "QobuzMetadataServiceTest", "DownloadTagSourceHelperTest", "DownloadTagSourceIdentityGuardTest" })]
    [InlineData("DeezSpoTag.Integrations/Qobuz/QobuzApiModels.cs", new[] { "QobuzMetadataServiceTest", "QobuzTrackResolverTest" })]
    [InlineData("DeezSpoTag.Integrations/Tidal/TidalAuthentication.cs", new[] { "TidalAccessTokenProviderTest", "TidalSpotifyResolutionGuardrailTest" })]
    [InlineData("DeezSpoTag.Services/Download/DownloadServiceExtensions.cs", new[] { "SpotifyIdResolverIdentityTest", "ProviderIntegrationSurfaceTest", "EngineFallbackCoordinatorProviderFailureTest" })]
    [InlineData("DeezSpoTag.Services/Download/QualityCatalog.cs", new[] { "DownloadQualityOrderMonotonicityTest", "SoundCloudApiSurfaceTest", "SoulseekQualityNormalizationTest", "ActualDownloadQualityLabelTest" })]
    [InlineData("DeezSpoTag.Services/Metadata/Qobuz/QobuzDiscoveryContext.cs", new[] { "QobuzTrackResolverTest", "QobuzFallbackSearchPreferenceRegressionTest" })]
    [InlineData("DeezSpoTag.Services/Download/Queue/DownloadQueueRepository.cs", new[] { "WatchlistApiContractTest", "WatchlistDurabilityRepositoryTest", "WatchlistLoadingPerformanceRegressionTest" })]
    [InlineData("DeezSpoTag.Services/Download/Queue/DownloadQueueRecoveryPolicy.cs", new[] { "WatchlistDurabilityRepositoryTest" })]
    [InlineData("DeezSpoTag.Tests/MatrixReliabilityCohortFixture.cs", new[] { "DownloadQueuePreResolutionRepositoryTest", "SixProviderMatrixTest", "HoldoutCorpusTest" })]
    [InlineData("DeezSpoTag.Web/Areas/Identity/Pages/_Layout.cshtml", new[] { "LoginViewPresentationTest", "IdentityLoginAntiforgeryGuardrailTest", "AssetUrlGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Controllers/ActivitiesController.cs", new[] { "ActivitiesControllerContractTest", "QueueItemErrorLineTest", "WatchlistSettingsBehaviorTest" })]
    [InlineData("DeezSpoTag.Web/Controllers/Api/AppleTracklistApiController.cs", new[] { "AppleTracklistNativePlaybackGuardrailTest", "AppleBrowseTest" })]
    [InlineData("DeezSpoTag.Web/Controllers/Api/MetadataAgentApiController.cs", new[] { "MetadataAgentArtistResolutionTest", "NavidromeApiClientArtistLookupTest" })]
    [InlineData("DeezSpoTag.Web/Controllers/Api/LibraryPlaylistWatchlistApiController.cs", new[] { "WatchlistApiContractTest", "PlaylistSyncTargetAggregationTest", "WatchlistStoredIdentitySyncGateTest", "WatchlistBlockedBulkTest", "MonitoredPlaylistPresentationGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Hubs/CrossDeviceSyncHub.cs", new[] { "NotificationSinkDispatchTest", "NotificationTransportAdapterTest", "SpotifyHomeFeedMvcActivationTest", "SpotifyHomeFeedLoadingTest" })]
    [InlineData("DeezSpoTag.Web/Services/AppleVideoAtmosCapabilityService.cs", new[] { "AtmosPipelineGuardrailTest", "AppleAtmosVariantSelectionTest" })]
    [InlineData("DeezSpoTag.Web/Services/ArtistWatchService.cs", new[] { "ArtistWatchAlbumGroupSelectionTest", "PlaylistSyncTargetAggregationTest", "WatchlistRunCoordinatorHardeningTest", "WatchlistSettingsBehaviorTest" })]
    [InlineData("DeezSpoTag.Web/Services/AudioCollisionDedupe.cs", new[] { "DuplicateQualityPreferenceTest" })]
    [InlineData("DeezSpoTag.Web/Services/BoomplayMetadataService.cs", new[] { "BoomplayClassificationMetadataTest", "BoomplayReliabilityGuardTest" })]
    [InlineData("DeezSpoTag.Web/Services/CoverPort/CoverArtArchiveCoverSource.cs", new[] { "CoverSourceErrorPolicyTest", "ArtworkFallbackHelperTest", "DownloadEngineArtworkHelperTest" })]
    [InlineData("DeezSpoTag.Web/Services/CoverPort/DeezerCoverSource.cs", new[] { "CoverSourceErrorPolicyTest", "ArtworkFallbackHelperTest", "DownloadEngineArtworkHelperTest" })]
    [InlineData("DeezSpoTag.Web/Services/CoverPort/DiscogsCoverSource.cs", new[] { "CoverSourceErrorPolicyTest", "ArtworkFallbackHelperTest", "DownloadEngineArtworkHelperTest" })]
    [InlineData("DeezSpoTag.Web/Services/CoverPort/ItunesCoverSource.cs", new[] { "CoverSourceErrorPolicyTest", "ArtworkFallbackHelperTest", "DownloadEngineArtworkHelperTest" })]
    [InlineData("DeezSpoTag.Web/Services/CoverPort/LastFmCoverSource.cs", new[] { "CoverSourceErrorPolicyTest", "ArtworkFallbackHelperTest", "DownloadEngineArtworkHelperTest" })]
    [InlineData("DeezSpoTag.Web/Services/Favorites/QobuzFavoritesService.cs", new[] { "FavoritesProviderGuardrailTest", "FavoritesProviderRegistryTest" })]
    [InlineData("DeezSpoTag.Web/Services/FfmpegProcessFactory.cs", new[] { "DuplicateQualityPreferenceTest", "TrackAnalysisBackgroundServiceGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Services/PublicProviderRegistryBase.cs", new[] { "PublicProviderRegistrySharedTest", "FavoritesProviderRegistryTest" })]
    [InlineData("DeezSpoTag.Web/Services/QobuzPublicProviderRegistry.cs", new[] { "PublicProviderRegistrySharedTest", "QobuzQualityFallbackTest" })]
    [InlineData("DeezSpoTag.Web/Services/QualityScannerService.cs", new[] { "QualityChecksLibraryScopeTest", "QualityChecksSingleLibraryRunTest", "DeliveredAudioQualityGuardTest" })]
    [InlineData("DeezSpoTag.Web/Services/TidalPublicProviderRegistry.cs", new[] { "PublicProviderRegistrySharedTest", "TidalApiProviderSourceTest" })]
    [InlineData("DeezSpoTag.Web/Views/Login/Index.cshtml", new[] { "LoginViewPresentationTest", "IdentityLoginAntiforgeryGuardrailTest", "PublicApiProviderRenderingGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Views/Shared/_LoginPlatformIdentityScripts.cshtml", new[] { "LoginViewPresentationTest", "TabPreferenceConsolidationGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Views/Shared/_TrackQuickDownloadStyles.cshtml", new[] { "YouTubeBrowseTest", "AppleTracklistNativePlaybackGuardrailTest", "MediaSessionGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/wwwroot/js/video-preview.js", new[] { "DuplicationConsolidationTest", "AppleBrowseTest", "AssetUrlGuardrailTest", "MediaSessionGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/wwwroot/sw.js", new[] { "PwaInstallSupportGuardrailTest", "AssetUrlGuardrailTest", "SecurityHardeningGuardrailTest" })]
    [InlineData("DeezSpoTag.Core/Utils/ArtistNameNormalizer.cs", new[] { "ArtistNameNormalizerTest", "ArtistAliasServiceTest", "ShazamTrackIdentityTest", "PreTagAlbumOrganizationBoundaryTest" })]
    [InlineData("DeezSpoTag.Core/Utils/TrackTitleMatcher.cs", new[] { "TrackTitleMatcherTest", "AutoTagTitleIdentityTest", "ShazamTrackIdentityTest", "PreTagAlbumOrganizationBoundaryTest" })]
    [InlineData("DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.PlatformMatching.cs", new[] { "ShazamRecognitionReliabilityTest", "AutoTagReviewRoutingTest", "AutoTagServiceEligibilityTest", "PreTagAlbumOrganizationBoundaryTest" })]
    [InlineData("DeezSpoTag.Web/Services/AutoTag/ShazamMatcher.cs", new[] { "EnhancementFingerprintRecoveryGuardrailTest", "ShazamTrackIdentityTest", "ShazamMatcherPrivateHelpersTest", "AutoTagConsistencyLifecycleTest" })]
    [InlineData("DeezSpoTag.Web/Controllers/Api/ShazamApiController.cs", new[] { "ShazamLiveCaptureGuardrailTest", "ShazamRecognitionReliabilityTest" })]
    [InlineData("DeezSpoTag.Web/Services/AutoTag/LocalAutoTagRunner.Shazam.cs", new[] { "EnhancementFingerprintRecoveryGuardrailTest", "ShazamRecognitionReliabilityTest", "ShazamTrackIdentityTest", "AutoTagConsistencyLifecycleTest" })]
    [InlineData("DeezSpoTag.Web/Services/ShazamRecognitionService.cs", new[] { "ShazamRecognitionReliabilityTest", "ShazamTrackIdentityTest", "PreTagAlbumOrganizationBoundaryTest" })]
    [InlineData("DeezSpoTag.Services/Download/Shared/DeezSpoTagApp.cs", new[] { "DownloadQueueEnqueueHelperTest", "DownloadCancellationRegistryTest", "ManualUnavailableRetryLifecycleTest", "ActivitiesControllerContractTest" })]
    [InlineData("DeezSpoTag.Services/Download/Queue/VerificationRetryService.cs", new[] { "VerificationRetryServiceTest", "DownloadOrchestrationPendingMutationTest", "PublicApiVerificationStartTest" })]
    [InlineData("DeezSpoTag.Web/Services/PublicApiVerificationStart.cs", new[] { "PublicApiVerificationStartTest", "ZarzPublicApiParityTest" })]
    [InlineData("DeezSpoTag.Web/Services/DownloadOrchestrationService.cs", new[] { "DownloadOrchestrationPendingMutationTest", "VerificationRetryServiceTest", "DownloadWorkloadWindowTest" })]
    [InlineData("DeezSpoTag.Web/Services/KnownLibraryFileIngestionService.cs", new[] { "DownloadOrchestrationPendingMutationTest", "LibraryScanTriggerGuardrailTest" })]
    [InlineData("DeezSpoTag.Web/Services/KnownLibraryFilePathSet.cs", new[] { "DownloadOrchestrationPendingMutationTest", "LibraryScanTriggerGuardrailTest" })]
    public async Task AppendixAChangedPaths_SelectTheirMappedBehavioralRegressions(string sourcePath, string[] expectedTests)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync(sourcePath, "// non-DJ gap-closure candidate changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var expected in expectedTests)
        {
            Assert.Contains($"FullyQualifiedName~DeezSpoTag.Tests.{expected}.", fixture.Calls[1]);
        }
    }

    [Fact]
    public async Task MappedNonDjPath_DoesNotBroadenRunToUnrelatedSuites()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Web/Services/CoverPort/ItunesCoverSource.cs", "// cover source changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("CoverSourceErrorPolicyTest", fixture.Calls[1]);
        Assert.DoesNotContain("AutoTag", fixture.Calls[1]);
        Assert.DoesNotContain("PlaylistSync", fixture.Calls[1]);
        Assert.DoesNotContain("DownloadQueue", fixture.Calls[1]);
    }

    [Fact]
    public async Task PlexManualScanController_SelectsScopedScanRegressions()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        fixture.WriteFile("DeezSpoTag.Tests/PlexDestinationScanTest.cs", "public class PlexDestinationScanTest { }");
        await fixture.CommitFileAsync("DeezSpoTag.Web/Controllers/Api/MediaServerScanApiController.cs", "// scoped scan changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.PlexDestinationScanTest.", fixture.Calls[1]);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.LibraryScanTriggerGuardrailTest.", fixture.Calls[1]);
    }

    [Theory]
    [InlineData("DeezSpoTag.Services/DeezSpoTag.Services.csproj")]
    [InlineData("DeezSpoTag.Services/Utils/SqliteSchemaUtils.cs")]
    [InlineData("DeezSpoTag.Web/Controllers/Api/PersonalGenreApiController.cs")]
    [InlineData("DeezSpoTag.Web/Services/GenreIntelligenceResolutionContext.cs")]
    [InlineData("DeezSpoTag.Web/Services/PersonalGenreService.cs")]
    [InlineData("scripts/genre/build_genre_taxonomy.py")]
    [InlineData("scripts/genre/merge_regional_taxonomy.py")]
    [InlineData("scripts/genre/world_geography.py")]
    [InlineData("scripts/genre/un-m49-2026-11-28.tsv")]
    public async Task GenreIntelligenceCandidateFiles_SelectTheirMappedRegressions(string sourcePath)
    {
        var expectedTests = sourcePath switch
        {
            "DeezSpoTag.Services/DeezSpoTag.Services.csproj" => new[] { "GenreResearchGeoTest", "GenreTaxonomyCatalogTest" },
            "DeezSpoTag.Services/Utils/SqliteSchemaUtils.cs" => new[] { "PersonalGenreClassificationHistorySchemaTest", "GenreNormalizationMigrationTest" },
            "DeezSpoTag.Web/Controllers/Api/PersonalGenreApiController.cs" => new[] { "GenreVocabularySurfaceTest", "GenreVocabularyEditTest", "GenreTaxonomyRegionTest", "GenreNormalizationMigrationTest", "StyleConstructionPreviewTest" },
            "DeezSpoTag.Web/Services/PersonalGenreService.cs" => new[] { "GenreVocabularySurfaceTest", "GenreVocabularyEditTest", "GenreTaxonomyRegionTest", "GenreNormalizationMigrationTest", "StyleConstructionPreviewTest" },
            "DeezSpoTag.Web/Services/GenreIntelligenceResolutionContext.cs" => new[] { "GenreIntelligenceResolutionParityTest" },
            "scripts/genre/merge_regional_taxonomy.py" => new[] { "GenreEraTest", "GenreResearchGeoTest" },
            "scripts/genre/world_geography.py" or "scripts/genre/un-m49-2026-11-28.tsv" => new[] { "GenreResearchGeoTest" },
            _ => new[] { "GenreEraTest" },
        };

        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync(sourcePath, "// genre intelligence candidate changed");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var expected in expectedTests)
        {
            Assert.Contains($"FullyQualifiedName~DeezSpoTag.Tests.{expected}.", fixture.Calls[1]);
        }
    }

    [Fact]
    public async Task UnmappedSourceChange_BlocksWithoutRunningUnrelatedTests()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Web/Services/NewUnmappedService.cs", "// changed");
        var result = await fixture.RunAsync();
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unmapped", result.Output);
        Assert.Contains("NewUnmappedService.cs", result.Output);
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task DocumentationChange_DoesNotSelectUnrelatedTests()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("docs/example.md", "documentation only");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.StartsWith("build DeezSpoTag.Tests/", fixture.Calls[0]);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests.PublishingWorkflowGuardrailTest.", fixture.Calls[1]);
        Assert.DoesNotContain("AutoTag", fixture.Calls[1]);
    }

    [Theory]
    [InlineData("AGENTS.md", "PublishingWorkflowGuardrailTest")]
    [InlineData(".gitignore", "PublishingWorkflowGuardrailTest")]
    [InlineData("DeezSpoTag.Web/wwwroot/images/fixture.png", "AssetUrlGuardrailTest")]
    public async Task WorkflowAndIgnoreChanges_RunPublishingValidation(string path, string expectedTest)
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync(path, "workflow policy change");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests." + expectedTest + ".", fixture.Calls[1]);
    }

    [Theory]
    [InlineData("AGENTS.md", true)]
    [InlineData("DeezSpoTag.Tests/PublicationPolicyTest.cs", false)]
    [InlineData("DeezSpoTag.Web/Tools/shazam_related/runtime.test.mjs", false)]
    [InlineData("DeezSpoTag.Web/Tools/shazam_related/runtime.ts", false)]
    [InlineData("DeezSpoTag.Web/Tools/shazam_related/runtime.mjs", true)]
    [InlineData("DeezSpoTag.Web/Tools/shazam_related/node_modules/fixture.js", true)]
    [InlineData("docs/superpowers/plans/temporary-plan.md", true)]
    [InlineData("docs/public-api-compatibility-matrix.md", true)]
    [InlineData("DeezSpoTag.Web/Reports/temporary-log.txt", true)]
    [InlineData("DeezSpoTag.Web/appsettings.Local.json", true)]
    [InlineData("nested/secrets.json", true)]
    [InlineData("nested/credentials.json", true)]
    [InlineData("nested/cookies.txt", true)]
    [InlineData("nested/private.key", true)]
    [InlineData("nested/id_ed25519", true)]
    [InlineData("mockups/genre-intelligence-normalization-review.html", true)]
    [InlineData("DeezSpoTag.Web/genre-intelligence-mockup.html", true)]
    [InlineData("DeezSpoTag.Web/wwwroot/css/autotag.css", false)]
    [InlineData("README.md", false)]
    [InlineData("nested/README.md", false)]
    [InlineData("docs/notifications/openwa-user-guide.md", false)]
    [InlineData("docs/notifications/2026-12-11-notification-repair-plan.md", true)]
    [InlineData("docs/screenshots/desktop.png", true)]
    [InlineData("Screenshots/desktop.png", true)]
    [InlineData("nested/screenshots/capture.jpg", true)]
    [InlineData("pages/capture.html", true)]
    [InlineData("pages/capture.htm", true)]
    public async Task RequiredSourceIsTrackableAndTemporaryOrPrivateFilesStayIgnored(string path, bool ignored)
    {
        var result = await RunGitAsync("check-ignore", "--no-index", "--", path);
        Assert.Equal(ignored ? 0 : 1, result.ExitCode);
        Assert.Equal(ignored, !string.IsNullOrWhiteSpace(result.Output));
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("DeezSpoTag.Web/docs/shazam-behavior.md")]
    public async Task TrackedMarkdown_RemainsTrackedAndIsNotIgnored(string path)
    {
        var tracked = await RunGitAsync("ls-files", "--error-unmatch", "--", path);
        Assert.Equal(0, tracked.ExitCode);
        Assert.Equal(path, tracked.Output.Trim());

        var ignored = await RunGitAsync("check-ignore", "--", path);
        Assert.Equal(1, ignored.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(ignored.Output));
    }

    [Fact]
    public async Task PreCommitHook_AllowsOnlyThePublishedMarkdownGuide()
    {
        using var fixture = await GuardrailFixture.CreateAsync();

        fixture.WriteFile("docs/notifications/openwa-user-guide.md", "# published guide");
        await fixture.GitAsync("add", "docs/notifications/openwa-user-guide.md");
        var allowed = await fixture.RunPreCommitAsync();
        Assert.Equal(0, allowed.ExitCode);

        fixture.WriteFile("docs/another-new-guide.md", "# must stay blocked");
        await fixture.GitAsync("add", "docs/another-new-guide.md");
        var blocked = await fixture.RunPreCommitAsync();
        Assert.NotEqual(0, blocked.ExitCode);
        Assert.Contains("Commit blocked: no new .md files may be committed.", blocked.Output, StringComparison.Ordinal);
        Assert.Contains("docs/another-new-guide.md", blocked.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PendingIntegrationAreas_HaveExecutableAffectedTestMappings()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        var areas = new[] {
            ("docs/notifications/openwa-templates.txt", "GroupedNotificationDeliveryTest"),
            ("docs/notifications/openwa-user-guide.md", "GroupedNotificationDeliveryTest"),
            (".githooks/pre-commit", "PublishingWorkflowGuardrailTest"),
            ("DeezSpoTag.Core/Models/Album.cs", "AlbumAwarenessTest"),
            ("DeezSpoTag.Core/Utils/FeaturedTitleMarker.cs", "FeaturedTitleMoveModeTest"),
            ("DeezSpoTag.Core/Models/Settings/MultiQualityDownloadSettings.cs", "DownloadEngineSettingsHelperTest"),
            ("DeezSpoTag.Integrations/Deezer/DeezerSessionManager.cs", "DeezerAuthenticationPathGuardrailTest"),
            ("DeezSpoTag.Web/Controllers/Api/AutoPlaylistsApiController.cs", "AutoPlaylistsControllerBehaviorTest"),
            ("DeezSpoTag.Web/Services/Audiomack/AudiomackApiClient.cs", "AudiomackPlatformTest"),
            ("DeezSpoTag.Web/Services/PlatformSyncConnectionProvider.cs", "PlaylistSyncReadinessTest"),
            ("DeezSpoTag.Web/Tools/shazam_related/runtime.ts", "ShazamRelatedRuntimeTest"),
            ("DeezSpoTag.Web/Views/Artist/Index.cshtml", "LibraryArtistCatalogueBrowserTest"),
            ("DeezSpoTag.Web/wwwroot/js/library.js", "LibraryAlbumMergeTest"),
            ("DeezSpoTag.Web/Program.cs", "LibraryAlbumMergeTest"),
            ("DeezSpoTag.Web/Services/LibraryAlbumMergeService.cs", "LibraryAlbumMergeTest"),
            ("DeezSpoTag.Web/Controllers/Api/LibraryAlbumMergeApiController.cs", "LibraryAlbumMergeTest"),
            ("DeezSpoTag.Web/Views/Library/Artist.cshtml", "ArtistVisualPickerNoDeletionGuardrailTest"),
            ("DeezSpoTag.Web/wwwroot/css/themes.css", "NotificationPreferenceWiringTest"),
            ("DeezSpoTag.Web/wwwroot/js/user-preferences.js", "DailyRecommendationSettingsTest"),
            ("navidrome plugin/deezspotag-metadata/plugin.wasm", "MetadataAgentArtistResolutionTest") };
        foreach (var (path, _) in areas) await fixture.CommitFileAsync(path, "fixture change");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var (_, test) in areas) Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests." + test + ".", fixture.Calls[1]);
    }

    [Fact]
    public async Task UnpublishedRangePaths_SelectTheirMappedRegressions()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        var areas = new[] {
            ("DeezSpoTag.Services/Download/AuthenticatedDeezerService.cs", "DeezerAuthenticationPathGuardrailTest"),
            ("DeezSpoTag.Services/Extensions/ServiceCollectionExtensions.cs", "DiscoverySpotlightServiceTest"),
            ("DeezSpoTag.Web/appsettings.json", "AppSettingsSecretGuardrailTest"),
            ("DeezSpoTag.Web/Controllers/Api/DiscoverySpotlightApiController.cs", "DiscoverySpotlightServiceTest"),
            ("DeezSpoTag.Web/Controllers/Api/PlatformRegistryApiController.cs", "AppleMusicIconThemeTest"),
            ("DeezSpoTag.Web/Controllers/HomeController.cs", "DiscoverySpotlightGuardrailTest"),
            ("DeezSpoTag.Web/Services/DiscoverySpotlight/DiscoverySpotlightModels.cs", "DiscoverySpotlightServiceTest"),
            ("DeezSpoTag.Web/Services/DiscoverySpotlight/DiscoverySpotlightRefreshHostedService.cs", "DiscoverySpotlightServiceTest"),
            ("DeezSpoTag.Web/Services/Favorites/AppleMusicFavoritesService.cs", "FavoritesProviderGuardrailTest"),
            ("DeezSpoTag.Web/Services/LinkMapping/DeezerLinkDescriptor.cs", "AudiomackBrowseTest"),
            ("DeezSpoTag.Web/Services/MediaServerSoundtrackModels.cs", "MediaServerSoundtrackTvUnitTest"),
            ("DeezSpoTag.Web/Views/About/Index.cshtml", "PublishingWorkflowGuardrailTest"),
            ("DeezSpoTag.Web/Views/MediaManagement/Index.cshtml", "MediaManagementSettingsTabRemovalGuardrailTest"),
            ("DeezSpoTag.Web/wwwroot/css/discovery-spotlight.css", "DiscoverySpotlightGuardrailTest"),
            ("DeezSpoTag.Web/wwwroot/js/discovery-spotlight.js", "DiscoverySpotlightGuardrailTest"),
            ("DeezSpoTag.Web/wwwroot/js/vendor/facefinder.bin", "DiscoverySpotlightGuardrailTest"),
            ("DeezSpoTag.Web/wwwroot/js/vendor/pico.js", "DiscoverySpotlightGuardrailTest"),
            ("docker-compose.yml", "PublishingWorkflowGuardrailTest"),
            (".dockerignore", "PublishingWorkflowGuardrailTest"),
            (".github/codeql/codeql-config.yml", "PublishingWorkflowGuardrailTest"),
            ("scripts/apple-wrapper-runtime-smoke.sh", "PublishingWorkflowGuardrailTest"),
            ("scripts/docker-dev.sh", "PublishingWorkflowGuardrailTest"),
            ("scripts/docker-parity-smoke.sh", "PublishingWorkflowGuardrailTest"),
            ("scripts/gen_amcore_account_tables.py", "AppleFairPlayIdentityTest"),
            ("scripts/gen_amcore_apple_roots.py", "AppleFairPlayIdentityTest"),
            ("scripts/gen_amcore_dfunc_tables.py", "AppleFairPlayIdentityTest"),
            ("scripts/gen_amcore_storefront_tables.py", "AppleFairPlayIdentityTest"),
            ("scripts/scan.sh", "SonarGuardrailParityTest"),
            ("scripts/transpile_amcore_guid_f1.py", "AppleFairPlayIdentityTest"),
            ("scripts/transpile_amcore_provisioning_adjust.py", "AppleFairPlayIdentityTest"),
            ("Tools/AppleMusicWrapper/Dockerfile", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/VERSION", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/build-image.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/build-wrapper.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/docker/apple-wrapper.env", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/docker/apple-wrapperctl.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runtime/app/Dockerfile", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runtime/app/entrypoint.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runtime/app/wrapper", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runv2/go.mod", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runv2/go.sum", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runv2/main.go", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/runv2/runv2.go", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/setup-rootfs-dev.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/setup-rootfs-mounts.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.dockerignore", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.env.example", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.gitattributes", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.github/workflows/build-debug.yml", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.github/workflows/build-for-x86_64.yml", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.github/workflows/build.yml", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.github/workflows/wrapper-qemu.yml", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.gitignore", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/.gitmodules", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/CMakeLists.txt", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/Dockerfile", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/cjson/cjson.c", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/cjson/cjson.h", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/cmdline.c", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/cmdline.h", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/compose.yaml", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/entrypoint.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/import.h", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/main.c", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/main.cpp", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/wrapper-rootless.c", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/wrapper.c", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/source/wrapper.ggo", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/systemd/apple-wrapper.env", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/systemd/apple-wrapper.service", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/systemd/apple-wrapperctl.sh", "AppleMusicWrapperSharedControlTest"),
            ("Tools/AppleMusicWrapper/systemd/install-systemd.sh", "AppleMusicWrapperSharedControlTest") };
        foreach (var (path, _) in areas) await fixture.CommitFileAsync(path, "fixture change");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        foreach (var (_, test) in areas) Assert.Contains("FullyQualifiedName~DeezSpoTag.Tests." + test + ".", fixture.Calls[1]);
    }

    [Fact]
    public async Task ManualChangedMode_StillIncludesUncommittedTests()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        fixture.WriteFile("DeezSpoTag.Tests/ExampleTest.cs", "public class ExampleTest { }");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("DeezSpoTag.Tests.ExampleTest.", fixture.Calls[1]);
    }

    [Fact]
    public async Task OverlappingMappings_RunEachSelectedClassOnlyOnce()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Web/Services/AmazonMusicMetadataService.cs", "// changed");
        await fixture.CommitFileAsync("DeezSpoTag.Tests/AmazonMusicMetadataApiGuardrailTest.cs", "public class AmazonMusicMetadataApiGuardrailTest { }");
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Equal(1, fixture.Calls[1].Split("FullyQualifiedName~DeezSpoTag.Tests.AmazonMusicMetadataApiGuardrailTest.").Length - 1);
    }

    [Fact]
    public async Task ExplicitFullMode_RetainsFullSuiteAndBuildsOnlyOnce()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        var result = await fixture.RunAsync(mode: "full");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.DoesNotContain("--filter", fixture.Calls[1]);
        Assert.Contains("--no-build --no-restore", fixture.Calls[1]);
    }

    [Fact]
    public async Task TestFailure_DoesNotReportGuardrailsPassed()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Tests/ExampleTest.cs", "public class ExampleTest { }");
        var result = await fixture.RunAsync(testExit: "23");
        Assert.Equal(23, result.ExitCode);
        Assert.DoesNotContain("Guardrails passed.", result.Output);
    }

    [Fact]
    public async Task PrePush_UsesDestinationCommitAndExcludesUnpublishedWorkingTreeChanges()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Tests/EarlierTest.cs", "public class EarlierTest { }");
        var remoteSha = await fixture.GitAsync("rev-parse", "HEAD");
        await fixture.CommitFileAsync("DeezSpoTag.Tests/ExampleTest.cs", "public class ExampleTest { }");
        fixture.WriteFile("DeezSpoTag.Web/Services/UncommittedService.cs", "// not being pushed");
        var result = await fixture.RunHookAsync(remoteSha);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("ExampleTest", fixture.Calls[1]);
        Assert.DoesNotContain("EarlierTest", fixture.Calls[1]);
    }

    [Fact]
    public async Task PrePush_ExplicitFullModeChecksUnmappedChangesWithoutSkippingTests()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        var remoteSha = await fixture.GitAsync("rev-parse", "HEAD");
        await fixture.CommitFileAsync("UnmappedSource.cs", "// requires the complete suite");
        var result = await fixture.RunHookAsync(remoteSha, mode: "full");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.StartsWith("build DeezSpoTag.Tests/", fixture.Calls[0]);
        Assert.StartsWith("test DeezSpoTag.Tests/", fixture.Calls[1]);
        Assert.DoesNotContain("--filter", fixture.Calls[1]);
    }

    [Fact]
    public async Task PrePush_ExplicitFullModeStillBlocksTestFailures()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        var result = await fixture.RunHookAsync(fixture.BaseSha, mode: "full", testExit: "23");
        Assert.Equal(23, result.ExitCode);
        Assert.DoesNotContain("Guardrails passed.", result.Output);
    }

    [Fact]
    public async Task PrePush_RejectsDivergedDestinationBeforeBuilding()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Tests/RemoteTest.cs", "public class RemoteTest { }");
        var remoteSha = await fixture.GitAsync("rev-parse", "HEAD");
        await fixture.GitAsync("reset", "--hard", fixture.BaseSha);
        await fixture.CommitFileAsync("DeezSpoTag.Tests/ExampleTest.cs", "public class ExampleTest { }");
        var result = await fixture.RunHookAsync(remoteSha);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("merge", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Calls);
    }

    [Fact]
    public async Task ChangedSource_SelectsAffectedTestsWhenRipgrepIsUnavailable()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        await fixture.CommitFileAsync("DeezSpoTag.Web/Services/AmazonMusicMetadataService.cs", "// changed");
        await fixture.DisableRipgrepAsync();
        var result = await fixture.RunAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, fixture.Calls.Length);
        Assert.Contains("AmazonMusicMetadataApiGuardrailTest", fixture.Calls[1]);
    }

    [Fact]
    public async Task TemporaryRepository_CommitsDoNotStartAutomaticMaintenance()
    {
        using var fixture = await GuardrailFixture.CreateAsync();
        fixture.WriteFile("fixture.txt", "maintenance regression");
        await fixture.GitAsync("add", "fixture.txt");
        var trace = await fixture.TraceGitAsync("commit", "-m", "fixture change");
        foreach (var line in trace.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var entry = JsonDocument.Parse(line);
            if (entry.RootElement.GetProperty("event").GetString() == "child_start")
            {
                Assert.DoesNotContain("maintenance", entry.RootElement.GetProperty("argv")
                    .EnumerateArray().Select(argument => argument.GetString()));
            }
        }
    }

    private sealed class GuardrailFixture : IDisposable
    {
        private readonly string directory = Path.Join(Path.GetTempPath(), "guardrail-selection-" + Guid.NewGuid());
        public string BaseSha { get; private set; } = "";
        public string[] Calls => File.Exists(Path.Join(directory, "calls")) ? File.ReadAllLines(Path.Join(directory, "calls")) : [];

        private GuardrailFixture() { }

        public static async Task<GuardrailFixture> CreateAsync()
        {
            var fixture = new GuardrailFixture();
            await fixture.InitializeAsync();
            return fixture;
        }

        private async Task InitializeAsync()
        {
            Directory.CreateDirectory(directory);
            WriteFile("scripts/guardrails.sh", File.ReadAllText(Path.Join(ResolveSrcRoot(), "scripts/guardrails.sh")));
            WriteFile(".githooks/pre-push", File.ReadAllText(Path.Join(ResolveSrcRoot(), ".githooks/pre-push")));
            WriteFile(".githooks/pre-commit", File.ReadAllText(Path.Join(ResolveSrcRoot(), ".githooks/pre-commit")));
            WriteFile("DeezSpoTag.Tests/DeezSpoTag.Tests.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            foreach (var test in Directory.GetFiles(Path.Join(ResolveSrcRoot(), "DeezSpoTag.Tests"), "*Test.cs"))
                WriteFile("DeezSpoTag.Tests/" + Path.GetFileName(test), File.ReadAllText(test));
            WriteFile("bin/dotnet", "#!/usr/bin/env bash\nprintf '%s\\n' \"$*\" >> \"$TEST_CALLS\"\nif [[ \"$1\" == test ]]; then exit \"${TEST_EXIT:-0}\"; fi\n");
            await ExecuteAsync("chmod", ["+x", "bin/dotnet", "scripts/guardrails.sh", ".githooks/pre-commit"], []);
            await GitAsync("init", "-b", "main");
            // Disposable repositories must not outlive their awaited Git commands
            // through background maintenance that races recursive cleanup.
            await GitAsync("config", "maintenance.auto", "false");
            await GitAsync("config", "gc.auto", "0");
            await GitAsync("config", "user.email", "fixture@example.invalid");
            await GitAsync("config", "user.name", "Guardrail fixture");
            await GitAsync("add", ".");
            await GitAsync("commit", "-m", "fixture baseline");
            BaseSha = await GitAsync("rev-parse", "HEAD");
            await GitAsync("update-ref", "refs/remotes/origin/main", BaseSha);
        }

        public void WriteFile(string path, string content)
        {
            var fullPath = Path.Join(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }

        public async Task CommitFileAsync(string path, string content)
        {
            WriteFile(path, content);
            await GitAsync("add", path);
            await GitAsync("commit", "-m", "fixture change");
        }

        public async Task<string> GitAsync(params string[] args)
        {
            var result = await ExecuteAsync("git", args, []);
            Assert.Equal(0, result.ExitCode);
            return result.Output.Trim();
        }

        public async Task<string> TraceGitAsync(params string[] args)
        {
            var tracePath = Path.Join(directory, ".git", "process-trace.json");
            var result = await ExecuteAsync("git", args,
                new Dictionary<string, string> { ["GIT_TRACE2_EVENT"] = tracePath });
            Assert.Equal(0, result.ExitCode);
            return await File.ReadAllTextAsync(tracePath);
        }

        public Task<(int ExitCode, string Output)> RunPreCommitAsync()
            => ExecuteAsync("bash", [".githooks/pre-commit"], []);

        public Task<(int ExitCode, string Output)> RunAsync(string mode = "changed", string testExit = "0")
            => ExecuteAsync("bash", ["scripts/guardrails.sh"], new Dictionary<string, string> { ["GUARDRAILS_MODE"] = mode, ["TEST_EXIT"] = testExit });

        public async Task<(int ExitCode, string Output)> RunHookAsync(string remoteSha, string mode = "changed", string testExit = "0")
            => await ExecuteAsync("bash", [".githooks/pre-push", "origin", "unused"], new Dictionary<string, string> { ["GUARDRAILS_MODE"] = mode, ["TEST_EXIT"] = testExit }, $"refs/heads/main {await GitAsync("rev-parse", "HEAD")} refs/heads/main {remoteSha}\n");

        private async Task<(int ExitCode, string Output)> ExecuteAsync(string executable, string[] args, Dictionary<string, string> environment, string? input = null)
        {
            var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GUARDRAILS_", StringComparison.Ordinal)).ToArray()) start.Environment.Remove(key);
            start.Environment.Remove("DEEZSPOTAG_SKIP_GUARDRAILS");
            start.Environment["PATH"] = Path.Join(directory, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            start.Environment["TEST_CALLS"] = Path.Join(directory, "calls");
            foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
            using var process = Process.Start(start)!;
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, (await output) + (await error));
        }

        public async Task DisableRipgrepAsync()
        {
            WriteFile("bin/rg", "#!/usr/bin/env bash\nexit 127\n");
            WriteFile(".git/info/exclude", "bin/rg\n");
            var result = await ExecuteAsync("chmod", ["+x", "bin/rg"], []);
            Assert.Equal(0, result.ExitCode);
        }

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }

    private static async Task<(int ExitCode, string Output)> RunGitAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = ResolveSrcRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return (process.ExitCode, (await output) + (await error));
    }

    private static string ResolveSrcRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "Directory.Build.props")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
