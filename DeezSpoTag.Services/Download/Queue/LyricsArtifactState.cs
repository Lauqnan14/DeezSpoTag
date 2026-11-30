using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Utils;

namespace DeezSpoTag.Services.Download.Queue;

public sealed class LyricsArtifactState
{
    [JsonPropertyName("revision")]
    public long Revision { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "disabled";

    [JsonPropertyName("attemptId")]
    public string AttemptId { get; set; } = string.Empty;

    [JsonPropertyName("planFingerprint")]
    public string PlanFingerprint { get; set; } = string.Empty;

    [JsonPropertyName("requestedFormats")]
    public List<string> RequestedFormats { get; set; } = new();

    [JsonPropertyName("plainFallbackAllowed")]
    public bool PlainFallbackAllowed { get; set; }

    [JsonPropertyName("providers")]
    public List<string> Providers { get; set; } = new();

    [JsonPropertyName("providersAttempted")]
    public List<string> ProvidersAttempted { get; set; } = new();

    [JsonPropertyName("providerOutcomes")]
    public List<LyricsProviderOutcome> ProviderOutcomes { get; set; } = new();

    [JsonPropertyName("resolvedFormats")]
    public List<string> ResolvedFormats { get; set; } = new();

    [JsonPropertyName("downloadedFormats")]
    public List<string> DownloadedFormats { get; set; } = new();

    [JsonPropertyName("sourcesByFormat")]
    public Dictionary<string, string> SourcesByFormat { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("filesByFormat")]
    public Dictionary<string, string> FilesByFormat { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("lrcTiming")]
    public string? LrcTiming { get; set; }

    [JsonPropertyName("fileHashesByFormat")]
    public Dictionary<string, string> FileHashesByFormat { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("currentProvider")]
    public string? CurrentProvider { get; set; }

    [JsonPropertyName("lookupGoal")]
    public string? LookupGoal { get; set; }

    [JsonPropertyName("requestedOutputs")]
    public List<string> RequestedOutputs { get; set; } = new();

    [JsonPropertyName("resolvedOutputs")]
    public List<string> ResolvedOutputs { get; set; } = new();

    [JsonPropertyName("remainingOutputs")]
    public List<string> RemainingOutputs { get; set; } = new();

    [JsonPropertyName("latestProviderOutcome")]
    public string? LatestProviderOutcome { get; set; }

    [JsonPropertyName("incompleteReason")]
    public string? IncompleteReason { get; set; }

    public static LyricsArtifactState Fetching(LyricsResolutionPlan plan, LyricsArtifactState? previous = null)
    {
        var planFingerprint = BuildPlanFingerprint(plan);
        var canReusePrevious = previous == null
            || string.IsNullOrWhiteSpace(previous.PlanFingerprint)
            || string.Equals(previous.PlanFingerprint, planFingerprint, StringComparison.Ordinal);
        var verifiedFiles = canReusePrevious
            ? VerifyExistingFiles(previous?.FilesByFormat, previous?.FileHashesByFormat)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var verifiedFormats = NormalizeFormats(verifiedFiles.Keys);
        var state = new LyricsArtifactState
        {
            Revision = Math.Max(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                (previous?.Revision ?? 0) + 1),
            Status = plan.RequestedFormats.Count == 0 ? "disabled" : "fetching",
            AttemptId = Guid.NewGuid().ToString("N"),
            PlanFingerprint = planFingerprint,
            RequestedFormats = NormalizeFormats(plan.RequestedFormats),
            PlainFallbackAllowed = plan.PlainFallbackAllowed,
            Providers = NormalizeTokens(plan.Providers),
            ResolvedFormats = verifiedFormats.ToList(),
            DownloadedFormats = verifiedFormats.ToList(),
            SourcesByFormat = (previous?.SourcesByFormat ?? new Dictionary<string, string>())
                .Where(pair => verifiedFormats.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
            FilesByFormat = verifiedFiles,
            LrcTiming = verifiedFiles.ContainsKey("lrc") ? previous?.LrcTiming : null,
            FileHashesByFormat = verifiedFiles
                .Select(pair => new
                {
                    pair.Key,
                    Hash = TryComputeFileHash(DownloadPathResolver.ResolveIoPath(pair.Value))
                })
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Hash))
                .ToDictionary(pair => pair.Key, pair => pair.Hash!, StringComparer.OrdinalIgnoreCase)
        };
        state.SuppressPlainWhenRichExists();
        if (state.Satisfies(plan))
        {
            state.Status = "completed";
        }
        return state;
    }

    public bool Satisfies(LyricsResolutionPlan plan)
    {
        var available = ResolvedFormats
            .Concat(DownloadedFormats)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return plan.RequestedFormats.Count > 0
            && plan.RequestedFormats.All(format => available.Contains(format));
    }

    public void ApplyResolution(LyricsResolutionResult result)
    {
        Revision++;
        ProvidersAttempted = NormalizeTokens(result.ProvidersAttempted);
        ProviderOutcomes = result.ProviderOutcomes?.ToList() ?? new List<LyricsProviderOutcome>();
        foreach (var format in NormalizeFormats(result.ResolvedFormats)
            .Where(format => !ResolvedFormats.Contains(format, StringComparer.OrdinalIgnoreCase)))
        {
            ResolvedFormats.Add(format);
        }
        foreach (var pair in result.SourcesByFormat.Where(pair =>
                     ResolvedFormats.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)))
        {
            SourcesByFormat[pair.Key.ToLowerInvariant()] = pair.Value;
        }
        Error = result.Error;
        SuppressPlainWhenRichExists();
        if (result.Incomplete)
        {
            Status = "incomplete";
        }
        else
        {
            Status = ResolvedFormats.Count > 0 ? "resolved" : "unavailable";
        }
        CurrentProvider = null;
        LookupGoal = null;
        if (result.Incomplete)
        {
            IncompleteReason = result.Error;
        }
        else if (RemainingOutputs.Count > 0)
        {
            IncompleteReason = $"Requested lyrics not found: {string.Join(", ", RemainingOutputs)}.";
        }
        else
        {
            IncompleteReason = null;
        }
    }

    public void ApplyProgress(LyricsResolutionProgress progress)
    {
        Revision++;
        var lookupActive = string.Equals(progress.Phase, "provider-started", StringComparison.OrdinalIgnoreCase);
        CurrentProvider = lookupActive ? progress.Provider : null;
        LookupGoal = lookupActive ? progress.LookupGoal : null;
        RequestedOutputs = NormalizeTokens(progress.RequestedOutputs);
        ResolvedOutputs = NormalizeTokens(progress.ResolvedOutputs);
        RemainingOutputs = NormalizeTokens(progress.RemainingOutputs);
        LatestProviderOutcome = progress.Outcome;
        if (progress.Incomplete)
        {
            IncompleteReason = progress.Detail;
        }

        // Publish formats as they resolve so the queue can render badges while later capability
        // rounds are still running, instead of only once the whole chain has drained. The timing
        // is only overwritten when the resolver actually reported one, so a value derived from
        // an already written sidecar is never clobbered mid-chain.
        var resolvedFormats = NormalizeFormats(progress.ResolvedFormats);
        if (resolvedFormats.Count > 0)
        {
            foreach (var format in resolvedFormats
                .Where(format => !ResolvedFormats.Contains(format, StringComparer.OrdinalIgnoreCase)))
            {
                ResolvedFormats.Add(format);
            }

            if (!string.IsNullOrWhiteSpace(progress.LrcTiming))
            {
                LrcTiming = progress.LrcTiming.Trim().ToLowerInvariant();
            }

            SuppressPlainWhenRichExists();
        }

        if (!string.Equals(progress.Phase, "completed", StringComparison.OrdinalIgnoreCase))
        {
            Status = "fetching";
        }
    }

    public void ApplyDownloadedFiles(IReadOnlyDictionary<string, string> filesByFormat)
    {
        Revision++;
        FilesByFormat = filesByFormat
            .Where(pair => IsSupportedFormat(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(
                pair => pair.Key.Trim().ToLowerInvariant(),
                pair => DownloadPathResolver.NormalizeDisplayPath(pair.Value),
                StringComparer.OrdinalIgnoreCase);
        DownloadedFormats = NormalizeFormats(FilesByFormat.Keys);
        FileHashesByFormat = FilesByFormat
            .Select(pair => new
            {
                pair.Key,
                Hash = TryComputeFileHash(DownloadPathResolver.ResolveIoPath(pair.Value))
            })
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Hash))
            .ToDictionary(pair => pair.Key, pair => pair.Hash!, StringComparer.OrdinalIgnoreCase);
        foreach (var format in DownloadedFormats
            .Where(format => !ResolvedFormats.Contains(format, StringComparer.OrdinalIgnoreCase)))
        {
            ResolvedFormats.Add(format);
        }
        LrcTiming = ResolveLrcTiming();
        SuppressPlainWhenRichExists();
        if (!string.Equals(Status, "incomplete", StringComparison.OrdinalIgnoreCase))
        {
            Status = ResolvedFormats.Count > 0 ? "completed" : Status;
        }
    }

    private string? ResolveLrcTiming()
    {
        if (!FilesByFormat.TryGetValue("lrc", out var lrcPath) || string.IsNullOrWhiteSpace(lrcPath))
        {
            return null;
        }

        try
        {
            var path = DownloadPathResolver.ResolveIoPath(lrcPath);
            return File.Exists(path) && LrcContent.IsWordSynchronized(File.ReadAllText(path))
                ? "word"
                : "line";
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    public bool HasLyricsArtifacts()
        => RequestedFormats.Count > 0
           || ResolvedFormats.Count > 0
           || DownloadedFormats.Count > 0
           || FilesByFormat.Count > 0;

    private void SuppressPlainWhenRichExists()
    {
        var hasRich = ResolvedFormats.Contains("ttml", StringComparer.OrdinalIgnoreCase)
            || ResolvedFormats.Contains("lrc", StringComparer.OrdinalIgnoreCase)
            || DownloadedFormats.Contains("ttml", StringComparer.OrdinalIgnoreCase)
            || DownloadedFormats.Contains("lrc", StringComparer.OrdinalIgnoreCase);
        if (!hasRich)
        {
            return;
        }

        ResolvedFormats.RemoveAll(format => string.Equals(format, "txt", StringComparison.OrdinalIgnoreCase));
        DownloadedFormats.RemoveAll(format => string.Equals(format, "txt", StringComparison.OrdinalIgnoreCase));
        SourcesByFormat.Remove("txt");
        FilesByFormat.Remove("txt");
        FileHashesByFormat?.Remove("txt");
    }

    private static bool IsSupportedFormat(string format)
        => format.Trim().ToLowerInvariant() is "ttml" or "lrc" or "txt";

    private static Dictionary<string, string> VerifyExistingFiles(
        Dictionary<string, string>? filesByFormat,
        Dictionary<string, string>? hashesByFormat)
    {
        if (filesByFormat == null)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in filesByFormat)
        {
            if (VerifyExistingFile(pair.Key, pair.Value, hashesByFormat) is { } file)
            {
                verified[file.Format] = file.Path;
            }
        }
        return verified;
    }

    private static (string Format, string Path)? VerifyExistingFile(
        string rawFormat,
        string rawPath,
        Dictionary<string, string>? hashesByFormat)
    {
        var format = rawFormat.Trim().ToLowerInvariant();
        if (!IsSupportedFormat(format) || string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        var path = DownloadPathResolver.ResolveIoPath(rawPath);
        if (!File.Exists(path)
            || !string.Equals(
                Path.GetExtension(path),
                $".{format}",
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            if (new FileInfo(path).Length <= 0)
            {
                return null;
            }

            var actualHash = ComputeFileHash(path);
            if (hashesByFormat?.TryGetValue(format, out var expectedHash) == true
                && !string.IsNullOrWhiteSpace(expectedHash)
                && !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return (format, DownloadPathResolver.NormalizeDisplayPath(path));
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // Missing or unreadable artifacts are intentionally refetched.
            return null;
        }
    }

    private static string BuildPlanFingerprint(LyricsResolutionPlan plan)
    {
        var value = $"{string.Join(',', NormalizeFormats(plan.RequestedFormats))}\u001f"
            + $"{string.Join(',', NormalizeTokens(plan.Providers))}\u001f"
            + plan.PlainFallbackAllowed;

        // Compatibility: a plan whose resolved rich order is the legacy default (or
        // absent for legacy callers) must hash exactly like the pre-feature
        // fingerprint so older verified checkpoints keep their reuse eligibility.
        // The plain token is dropped before the comparison — plain lyrics are pinned
        // last in every plan and their availability is already encoded by
        // PlainFallbackAllowed, so a "default + unsynced-lyrics" order (what the UI
        // saves when plain lyrics are enabled) is fingerprint-identical to legacy.
        // Only a customized rich order extends the fingerprint, which is what keeps
        // stale artifacts of one custom order from silently satisfying another.
        var richOrder = string.IsNullOrWhiteSpace(plan.TypeOrder)
            ? null
            : LyricsSettingsPolicy.GetRichLyricsTypeOrder(plan.TypeOrder);
        if (!string.IsNullOrEmpty(richOrder)
            && !string.Equals(richOrder, LyricsSettingsPolicy.DefaultLyricsTypeOrder, StringComparison.OrdinalIgnoreCase))
        {
            value += $"\u001f{richOrder}";
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static string ComputeFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? TryComputeFileHash(string path)
    {
        try
        {
            return File.Exists(path) ? ComputeFileHash(path) : null;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    private static List<string> NormalizeFormats(IEnumerable<string> formats)
        => formats.Select(static value => value.Trim().ToLowerInvariant())
            .Where(static value => value is "ttml" or "lrc" or "txt")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<string> NormalizeTokens(IEnumerable<string> values)
        => values.Select(static value => value.Trim().ToLowerInvariant())
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
