using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Apple;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class AnimatedArtworkSizeBudgetTest
{
    [Fact]
    public void MaxSizeDefaultsToTenMegabytes()
    {
        var settings = new DeezSpoTagSettings();

        Assert.Equal(10, settings.AnimatedArtworkMaxSizeMb);
        Assert.Equal(10, AppleQueueHelpers.ResolveAnimatedArtworkMaxSizeMb(settings));
        Assert.Equal(10, AppleQueueHelpers.DefaultAnimatedArtworkMaxSizeMb);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(25, 25)]
    [InlineData(5000, 200)]
    public void MaxSizeIsNormalizedIntoASupportedRange(int configured, int expected)
    {
        var settings = new DeezSpoTagSettings { AnimatedArtworkMaxSizeMb = configured };

        Assert.Equal(expected, AppleQueueHelpers.ResolveAnimatedArtworkMaxSizeMb(settings));
    }

    [Fact]
    public void GifEncodingUsesAPaletteSoColoursAreNotCrushed()
    {
        var source = ReadHelpers();

        Assert.Contains("palettegen=stats_mode=diff", source, StringComparison.Ordinal);
        Assert.Contains("paletteuse=dither=", source, StringComparison.Ordinal);
    }

    [Fact]
    public void EncodeLadderStepsDownAndNeverUpscales()
    {
        var source = ReadHelpers();

        Assert.Contains("GetAnimatedArtworkEncodeLadder", source, StringComparison.Ordinal);
        Assert.Contains("scale='min(iw,", source, StringComparison.Ordinal);
        Assert.DoesNotContain("startInfo.ArgumentList.Add(\"fps=15,scale=iw:-2:flags=lanczos\");", source, StringComparison.Ordinal);
        Assert.DoesNotContain("new AnimatedArtworkEncodeRung(0, 90, 15)", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkEncodeDurationSeconds", source, StringComparison.Ordinal);
        Assert.Contains("new AnimatedArtworkEncodeRung(1200, 92, 12)", source, StringComparison.Ordinal);
        Assert.Contains("new AnimatedArtworkEncodeRung(640, 0, 12", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkMaxFps", source, StringComparison.Ordinal);
        Assert.Contains("startInfo.ArgumentList.Add(\"-map\");", source, StringComparison.Ordinal);
        Assert.Contains("startInfo.ArgumentList.Add(\"-frames:v\");", source, StringComparison.Ordinal);
    }

    [Fact]
    public void EncodeLadderStartsHighAndStepsDownWithinTheBudget()
    {
        var source = ReadHelpers();

        var highQualityWebp = source.IndexOf("new AnimatedArtworkEncodeRung(1200, 92, 12)", StringComparison.Ordinal);
        var lowQualityWebp = source.IndexOf("new AnimatedArtworkEncodeRung(240, 55, 5)", StringComparison.Ordinal);
        var highQualityGif = source.IndexOf("new AnimatedArtworkEncodeRung(640, 0, 12, \"bayer:bayer_scale=4\")", StringComparison.Ordinal);
        var lowQualityGif = source.IndexOf("new AnimatedArtworkEncodeRung(200, 0, 5, \"none\")", StringComparison.Ordinal);

        Assert.True(highQualityWebp >= 0, "Square WebP must start with a high-quality rung.");
        Assert.True(lowQualityWebp > highQualityWebp, "Square WebP must only step down after trying higher quality.");
        Assert.True(highQualityGif >= 0, "Square GIF must start with a higher-resolution rung.");
        Assert.True(lowQualityGif > highQualityGif, "Square GIF must only step down after trying higher quality.");
    }

    [Fact]
    public void EncoderKnobIsPredictedTowardTheBudget()
    {
        var source = ReadHelpers();

        Assert.Contains("EncodeAnimatedArtworkRungAsync", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkWebpQualityFloor", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkGifFpsFloor", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkMp4CrfSpan", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkMaxEncodeProbes", source, StringComparison.Ordinal);
        // The knob is predicted from the first oversize probe and refined by interpolation
        // toward a target just under the hard budget cap, instead of blind bisection.
        Assert.Contains("PredictAnimatedArtworkKnob", source, StringComparison.Ordinal);
        Assert.Contains("InterpolateAnimatedArtworkKnob", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkTargetBudgetFraction", source, StringComparison.Ordinal);
        // The best candidate is the largest one that fits, not the smallest overall.
        Assert.Contains("probe.FittingLength > bestFittingLength", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ProbeSourcesAreReusedThroughAFastIntermediate()
    {
        var source = ReadHelpers();

        Assert.Contains("AnimatedArtworkProbeContext", source, StringComparison.Ordinal);
        Assert.Contains("ResolveSourceAsync", source, StringComparison.Ordinal);
        Assert.Contains("CreateAnimatedArtworkIntermediateAsync", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkIntermediateCrf", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkMaxIntermediateEntries", source, StringComparison.Ordinal);
        // The intermediate is built once per source and shared across probe formats.
        Assert.Contains("TryGetAnimatedArtworkIntermediate(_inputUrl)", source, StringComparison.Ordinal);
        // Preferred intermediate is a stream copy (no encode CPU); the CRF12 re-encode
        // remains only as a fallback for sources that cannot be remuxed by copying.
        Assert.Contains("CreateAnimatedArtworkIntermediateCopyStartInfo", source, StringComparison.Ordinal);
    }

    [Fact]
    public void OversizeArtworkIsNeverRetainedAsBestEffort()
    {
        var source = ReadHelpers();

        // The configured budget is a hard cap: finalisation only ever moves a fitting
        // candidate to the output path, and no code path writes a legitimising marker.
        Assert.DoesNotContain("WriteAnimatedArtworkBudgetMarker(outputPath, maxSizeBytes);", source, StringComparison.Ordinal);
        Assert.Contains("var chosenPath = candidates.BestFittingPath;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TallAnimatedArtworkSharesTheSquareSizeBudget()
    {
        var source = ReadHelpers();

        Assert.Contains("ResolveAnimatedArtworkOutputMaxSizeBytes", source, StringComparison.Ordinal);
        Assert.Contains("=> ResolveAnimatedArtworkMaxSizeBytes(request);", source, StringComparison.Ordinal);
        Assert.Contains("Path.Join(outputDir, stems.Tall),\n                outputFormats,\n                maxSizeBytes,", source, StringComparison.Ordinal);
        Assert.DoesNotContain("maxSizeBytes: 0", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOversizeOutputIsNeverValidEvenWithALegacyBudgetMarker()
    {
        var root = CreateTempDirectory();
        var oversize = Path.Join(root, "cover.webp");
        await File.WriteAllBytesAsync(oversize, BuildFakeWebpBytes(2L * 1024 * 1024));
        var request = () => new AppleQueueHelpers.AnimatedArtworkSaveRequest
        {
            OutputDir = root,
            BaseFileName = "cover",
            OutputFormats = new[] { "webp" },
            MaxSizeMb = 1,
            Logger = NullLogger.Instance
        };

        Assert.False(
            AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(request()),
            "An oversize file without a budget marker must not be treated as valid.");

        await File.WriteAllTextAsync(
            Path.Join(root, "cover.webp.size-budget"),
            (1L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(
            AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(request()),
            "A legacy budget marker must not legitimise an oversize file; the budget is a hard cap.");

        await File.WriteAllTextAsync(
            Path.Join(root, "cover.webp.size-budget"),
            (5L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(
            AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(request()),
            "A budget marker recorded against a different budget must not satisfy the current budget.");
    }

    [Fact]
    public void FfmpegFailuresAreNoLongerSilenced()
    {
        var source = ReadHelpers();

        Assert.DoesNotContain("startInfo.ArgumentList.Add(\"quiet\");", source, StringComparison.Ordinal);
        Assert.Contains("result.StdError.Trim()", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AnimatedArtworkFfmpegIsBoundedAndDoesNotRunUnbounded()
    {
        var source = ReadHelpers();

        Assert.Contains("AnimatedArtworkFfmpegGate", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkFfmpegMaxConcurrency = 2", source, StringComparison.Ordinal);
        Assert.Contains("AnimatedArtworkFfmpegTimeout", source, StringComparison.Ordinal);
        Assert.Contains("process.Kill(entireProcessTree: true)", source, StringComparison.Ordinal);
        Assert.Contains("startInfo.ArgumentList.Add(\"-nostdin\");", source, StringComparison.Ordinal);
        Assert.Contains("startInfo.ArgumentList.Add(\"-threads\");", source, StringComparison.Ordinal);
        Assert.Contains("startInfo.ArgumentList.Add(\"1\");", source, StringComparison.Ordinal);
        // Filter-graph threading is bounded too, not just the encoder process count.
        Assert.Contains("startInfo.ArgumentList.Add(\"-filter_threads\");", source, StringComparison.Ordinal);
        Assert.Contains("startInfo.ArgumentList.Add(\"-filter_complex_threads\");", source, StringComparison.Ordinal);
        // Variant and format conversions may overlap, but only within the gate above:
        // simultaneous ffmpeg processes (and thus peak CPU) stay bounded at the gate size.
        Assert.Contains("await Task.WhenAll(variantTasks)", source, StringComparison.Ordinal);
        Assert.Contains("await Task.WhenAll(formatTasks)", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebpIsReEncodedUntilItFitsTheConfiguredBudget()
    {
        var root = CreateTempDirectory();
        await BuildOversizedSourceAsync(Path.Join(root, "cover.mp4"));

        var savedPaths = await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "cover",
                OutputFormats = new[] { "webp" },
                MaxSizeMb = 2,
                Logger = NullLogger.Instance
            },
            NullLogger.Instance,
            CancellationToken.None);

        var webp = Path.Join(root, "cover.webp");
        Assert.Contains(webp, savedPaths);
        var length = new FileInfo(webp).Length;
        Assert.True(length > 0, "The webp variant was not produced.");
        Assert.True(
            length <= 2L * 1024 * 1024,
            $"webp was {length} bytes, which exceeds the 2 MB budget.");
        Assert.True(
            length >= 1_600_000,
            $"webp was only {length} bytes; the budget search must land near the 2 MB budget instead of over-compressing.");
    }

    [Fact]
    public async Task GifIsReEncodedUntilItFitsTheConfiguredBudget()
    {
        var root = CreateTempDirectory();
        await BuildOversizedSourceAsync(Path.Join(root, "cover.mp4"));

        var savedPaths = await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "cover",
                OutputFormats = new[] { "gif" },
                MaxSizeMb = 2,
                Logger = NullLogger.Instance
            },
            NullLogger.Instance,
            CancellationToken.None);

        var gif = Path.Join(root, "cover.gif");
        Assert.Contains(gif, savedPaths);
        var length = new FileInfo(gif).Length;
        Assert.True(length > 0, "The gif variant was not produced.");
        Assert.True(
            length <= 2L * 1024 * 1024,
            $"gif was {length} bytes, which exceeds the 2 MB budget.");
        Assert.True(
            length >= 1_200_000,
            $"gif was only {length} bytes; the budget search must land near the 2 MB budget instead of over-compressing.");
    }

    [Fact]
    public async Task Mp4IsReEncodedToNearTheBudgetWithoutExceedingIt()
    {
        var root = CreateTempDirectory();
        await BuildOversizedSourceAsync(Path.Join(root, "cover.mp4"));

        var savedPaths = await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "cover",
                OutputFormats = new[] { "mp4" },
                MaxSizeMb = 1,
                Logger = NullLogger.Instance
            },
            NullLogger.Instance,
            CancellationToken.None);

        var mp4 = Path.Join(root, "cover.mp4");
        Assert.Contains(mp4, savedPaths);
        var length = new FileInfo(mp4).Length;
        Assert.True(
            length <= 1024L * 1024,
            $"mp4 was {length} bytes, which exceeds the 1 MB hard budget.");
        Assert.True(
            length >= 500_000,
            $"mp4 was only {length} bytes; the CRF search must land near the budget instead of a coarse first-fit rung.");
    }

    [Fact]
    public async Task WebpAtATinyBudgetStillFitsTheHardCap()
    {
        var root = CreateTempDirectory();
        await BuildOversizedSourceAsync(Path.Join(root, "cover.mp4"));

        var savedPaths = await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "cover",
                OutputFormats = new[] { "webp" },
                MaxSizeMb = 1,
                Logger = NullLogger.Instance
            },
            NullLogger.Instance,
            CancellationToken.None);

        var webp = Path.Join(root, "cover.webp");
        Assert.Contains(webp, savedPaths);
        var length = new FileInfo(webp).Length;
        Assert.True(
            length <= 1024L * 1024,
            $"webp was {length} bytes, which exceeds the 1 MB hard budget.");
        Assert.True(
            length >= 400_000,
            $"webp was only {length} bytes; even at a tiny budget the search must use most of it.");
    }

    [Fact]
    public async Task ExistingOversizeMp4IsConvertedInPlaceWithoutLosingOtherFormats()
    {
        var root = CreateTempDirectory();
        await BuildOversizedSourceAsync(Path.Join(root, "cover.mp4"));

        var request = new AppleQueueHelpers.AnimatedArtworkSaveRequest
        {
            OutputDir = root,
            BaseFileName = "cover",
            OutputFormats = new[] { "mp4", "webp" },
            MaxSizeMb = 1,
            Logger = NullLogger.Instance
        };
        var savedPaths = await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            request,
            NullLogger.Instance,
            CancellationToken.None);

        // The oversize source MP4 doubles as the mp4 output path; converting it must not
        // destroy the source before the other formats have been encoded from it.
        Assert.Contains(Path.Join(root, "cover.mp4"), savedPaths);
        Assert.Contains(Path.Join(root, "cover.webp"), savedPaths);
        Assert.True(
            new FileInfo(Path.Join(root, "cover.mp4")).Length <= 1024L * 1024,
            "The re-encoded mp4 exceeds the 1 MB hard budget.");
        Assert.True(
            new FileInfo(Path.Join(root, "cover.webp")).Length <= 1024L * 1024,
            "The webp converted from the oversize source exceeds the 1 MB hard budget.");
        Assert.True(
            AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(request),
            "Both in-place conversions must leave canonical outputs that satisfy the budget.");
    }

    [Fact]
    public void EmergencyRungProbesAreReservedFromTheGlobalCap()
    {
        var source = ReadHelpers();

        // Earlier rungs must not drain the global probe cap before the search reaches
        // the final emergency rung; otherwise a pathological source would end with no
        // fitting output even though the emergency geometry could fit the budget.
        Assert.Contains("AnimatedArtworkEmergencyProbeReserve", source, StringComparison.Ordinal);
        Assert.Contains("probeAllowance", source, StringComparison.Ordinal);
        Assert.Contains("isLastRung", source, StringComparison.Ordinal);
    }

    [Fact]
    public void AliasedFormatAndRemoteSourcesCannotCorruptParallelConversions()
    {
        var source = ReadHelpers();

        // A format whose output is the source file itself must run after the other
        // formats have finished reading that source.
        Assert.Contains("IsSameLocalFilePath(inputPath", source, StringComparison.Ordinal);
        Assert.Contains("aliasedFormats", source, StringComparison.Ordinal);
        // Same-path detection must never run Path.GetFullPath on a remote HLS URL.
        Assert.Contains("left.Contains(\"://\", StringComparison.Ordinal)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistVisualsHonourTheConfiguredAnimatedArtworkSize()
    {
        var source = File.ReadAllText(Path.Join(
            FindRepoRoot(), "DeezSpoTag.Web", "Services", "PlaylistVisualService.cs"));

        Assert.Contains(
            "ResolveAnimatedArtworkMaxSizeMb(_settingsService.LoadSettings())",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "MaxSizeMb = AppleQueueHelpers.DefaultAnimatedArtworkMaxSizeMb",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TechnicalTabAnimatedArtworkSizeSurvivesTheAutoTagStageSchema()
    {
        var source = File.ReadAllText(Path.Join(
            FindRepoRoot(), "DeezSpoTag.Web", "Services", "AutoTagService.StagePipeline.cs"));

        // The enrichment stage schema strips any config key it does not allow; the
        // Technical-tab animated artwork size (and file names) must be allowed through,
        // otherwise the user's configured budget is silently replaced by the default.
        Assert.Contains("\"animatedArtworkMaxSizeMb\"", source, StringComparison.Ordinal);
        Assert.Contains("\"animatedArtworkSquareFileName\"", source, StringComparison.Ordinal);
        Assert.Contains("\"animatedArtworkTallFileName\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestingWebpOnlyNeverWritesAnMp4()
    {
        var root = CreateTempDirectory();
        await BuildOversizedSourceAsync(Path.Join(root, "source.mp4"));

        await AppleQueueHelpers.SaveExistingAnimatedArtworkVariantsAsync(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "source",
                OutputFormats = new[] { "webp" },
                MaxSizeMb = 4,
                Logger = NullLogger.Instance
            },
            NullLogger.Instance,
            CancellationToken.None);

        Assert.True(File.Exists(Path.Join(root, "source.webp")));
        Assert.False(File.Exists(Path.Join(root, "source_tall.mp4")));
        Assert.Empty(Directory.GetFiles(root, "*.gif"));
    }

    [Fact]
    public async Task AnAlbumWithoutATallVariantIsTreatedAsComplete()
    {
        var root = CreateTempDirectory();
        await BuildSmallSourceAsync(Path.Join(root, "cover.webp"));

        var complete = AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "cover",
                OutputFormats = new[] { "webp" },
                Logger = NullLogger.Instance
            });

        Assert.True(complete, "A square-only album should not be re-resolved on every run.");
    }

    [Fact]
    public async Task TallOnlyAnimatedArtworkDoesNotSatisfyTheSquareVariant()
    {
        var root = CreateTempDirectory();
        await BuildSmallSourceAsync(Path.Join(root, "cover_tall.webp"));

        var complete = AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(
            new AppleQueueHelpers.AnimatedArtworkSaveRequest
            {
                OutputDir = root,
                BaseFileName = "cover",
                OutputFormats = new[] { "webp" },
                Logger = NullLogger.Instance
            });

        Assert.False(complete, "Tall animated artwork must not skip the required square variant.");
    }

    [Fact]
    public async Task DisabledVariantsAreNotRequiredForCompleteness()
    {
        var root = CreateTempDirectory();
        await BuildSmallSourceAsync(Path.Join(root, "cover_tall.webp"));

        var squareRequiredButMissing = new AppleQueueHelpers.AnimatedArtworkSaveRequest
        {
            OutputDir = root,
            BaseFileName = "cover",
            OutputFormats = new[] { "webp" },
            SaveTallVariant = false,
            Logger = NullLogger.Instance
        };
        Assert.False(
            AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(squareRequiredButMissing),
            "The square variant stays mandatory while Save square animated artwork is enabled.");

        var squareDisabled = new AppleQueueHelpers.AnimatedArtworkSaveRequest
        {
            OutputDir = root,
            BaseFileName = "cover",
            OutputFormats = new[] { "webp" },
            SaveSquareVariant = false,
            Logger = NullLogger.Instance
        };
        Assert.True(
            AppleQueueHelpers.AreAllCanonicalAnimatedArtworkOutputsValid(squareDisabled),
            "A tall-only request must be complete when the square variant is disabled.");
    }

    [Fact]
    public void SquareAndTallVariantsDefaultToEnabled()
    {
        var settings = new DeezSpoTagSettings();

        Assert.True(settings.SaveSquareAnimatedArtwork);
        Assert.True(settings.SaveTallAnimatedArtwork);
        Assert.True(settings.SaveAnimatedArtwork);
    }

    private static string ReadHelpers()
        => File.ReadAllText(Path.Join(
            FindRepoRoot(), "DeezSpoTag.Services", "Download", "Apple", "AppleQueueHelpers.cs"));

    private static string CreateTempDirectory()
    {
        var root = Path.Join(Path.GetTempPath(), "deezspotag-animated-budget", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static Task BuildOversizedSourceAsync(string path)
        => RunFfmpegAsync(
            "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1080x1080:rate=30",
            "-t", "12", "-c:v", "libx264", "-pix_fmt", "yuv420p", path);

    private static byte[] BuildFakeWebpBytes(long length)
    {
        var bytes = new byte[length];
        bytes[0] = (byte)'R';
        bytes[1] = (byte)'I';
        bytes[2] = (byte)'F';
        bytes[3] = (byte)'F';
        bytes[8] = (byte)'W';
        bytes[9] = (byte)'E';
        bytes[10] = (byte)'B';
        bytes[11] = (byte)'P';
        return bytes;
    }

    private static Task BuildSmallSourceAsync(string path)
        => RunFfmpegAsync(
            "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=64x64:rate=12",
            "-t", "1", "-loop", "0", path);

    private static async Task RunFfmpegAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stderr = process!.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
    }

    private static string FindRepoRoot()
    {
        var directory = Directory.GetCurrentDirectory();
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (Directory.Exists(Path.Join(directory, "DeezSpoTag.Web"))
                && Directory.Exists(Path.Join(directory, "DeezSpoTag.Tests")))
            {
                return directory;
            }

            directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
