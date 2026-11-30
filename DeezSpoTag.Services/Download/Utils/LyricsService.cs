using DeezSpoTag.Core.Models;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Utils;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using DeezSpoTag.Core.Models.Settings;
using System.Linq;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Security;
using DeezSpoTag.Services.Apple;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Xml;

namespace DeezSpoTag.Services.Download.Utils;

public sealed class LyricsProviderOptions
{
    public LrclibLyricsProviderOptions? Lrclib { get; init; }

    /// <summary>
    ///     The lyrics or cue file a Soulseek peer shipped, when the reader asked for it and one arrived.
    /// </summary>
    /// <remarks>
    ///     Null for every other engine and for every Soulseek download where the setting was off or the file
    ///     did not arrive, which is what keeps the peer provider inert unless it has something real to offer.
    /// </remarks>
    public string? PeerLyricsPath { get; init; }
}

public sealed class LrclibLyricsProviderOptions
{
    public int? DurationToleranceSeconds { get; init; }
    public bool? UseDurationHint { get; init; }
    public bool? SearchFallback { get; init; }
    public bool? PreferSynced { get; init; }
}

public sealed record SpotifyLyricsAuthToken(
    string AccessToken,
    string? Market,
    string? UserAgent);

public interface ISpotifyLyricsAuthProvider
{
    Task<SpotifyLyricsAuthToken?> GetAccessTokenAsync(CancellationToken cancellationToken);
}

public sealed record LyricsResolutionPlan(
    IReadOnlyList<string> RequestedFormats,
    IReadOnlyList<string> Providers,
    bool PlainFallbackAllowed)
{
    /// <summary>
    /// Normalized rich-type lookup priority (canonical CSV, plain pinned last) that
    /// produced this plan, or null for legacy callers. Part of the plan identity so
    /// completed artifacts of one order cannot silently satisfy another.
    /// </summary>
    public string? TypeOrder { get; init; }
}

/// <summary>
/// Capability tiers used to resolve lyrics. Rounds are attempted in declaration order and
/// gate each other: a later round is only entered when the earlier round's goal is unmet.
/// Providers inside a round are sequenced by the configured lyrics fallback order.
/// </summary>
public enum LyricsCapabilityRound
{
    /// <summary>Native word-timed TTML. Only providers that serve a real TTML document qualify.</summary>
    NativeTtml = 0,

    /// <summary>Word-timed (enhanced/karaoke) LRC. A line-synced LRC does not satisfy this round.</summary>
    WordSynchronizedLrc = 1,

    /// <summary>Line-synced LRC. Entered only when a line-synced fallback is acceptable.</summary>
    LineSynchronizedLrc = 2,

    /// <summary>Unsynced plain text, reached only when no provider offered rich lyrics.</summary>
    PlainText = 3
}

/// <summary>
/// One capability round: the goal, a human readable label, and the providers able to satisfy it
/// in lyrics fallback order.
/// </summary>
public sealed record LyricsRoundPlan(
    LyricsCapabilityRound Round,
    string Goal,
    IReadOnlyList<string> Providers);

public sealed record LyricsProviderOutcome(
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("detail")] string? Detail = null)
{
    public const string TransientFailureStatus = "transient-failure";

    public bool IsOperationalFailure => Status is TransientFailureStatus or "authentication-failure";
}

public sealed record LyricsResolutionProgress(
    string Phase,
    string? Provider,
    string? Outcome,
    IReadOnlyList<string> RequestedOutputs,
    IReadOnlyList<string> ResolvedOutputs,
    IReadOnlyList<string> RemainingOutputs,
    string? Detail = null,
    bool Incomplete = false)
{
    /// <summary>The active capability round's goal while a provider is being queried.</summary>
    public string? LookupGoal { get; init; }

    /// <summary>
    /// Formats resolved so far (ttml/lrc/txt). Published on every progress tick so the
    /// download queue can render lyrics badges as soon as a provider answers instead of
    /// only after the whole capability chain has drained.
    /// </summary>
    public IReadOnlyList<string> ResolvedFormats { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Timing of the resolved LRC ("word" or "line"), or null when no LRC is resolved yet.
    /// Lets the queue badge distinguish enhanced from line-synced lyrics before the sidecar
    /// file has been written to disk.
    /// </summary>
    public string? LrcTiming { get; init; }
}

public sealed record LyricsResolutionResult(
    LyricsBase? Lyrics,
    LyricsResolutionPlan Plan,
    IReadOnlyList<string> ProvidersAttempted,
    IReadOnlyList<string> ResolvedFormats,
    IReadOnlyDictionary<string, string> SourcesByFormat,
    string? Error,
    IReadOnlyList<LyricsProviderOutcome>? ProviderOutcomes = null,
    bool Incomplete = false);

public sealed record LyricsSaveResult(IReadOnlyDictionary<string, string> FilesByFormat)
{
    public static LyricsSaveResult Empty { get; } = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public bool LookupFailed { get; init; }

    public static LyricsSaveResult Failed { get; } = Empty with { LookupFailed = true };
}

/// <summary>
/// Enhanced lyrics service implementing refreezer's dual API approach
/// Provides robust lyrics fetching with Pipe API primary and GW API fallback
/// </summary>
public class LyricsService
{
    private readonly ILogger<LyricsService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly JwtTokenService _jwtTokenService;
    private readonly AuthenticatedDeezerService _authenticatedDeezerService;
    private readonly DeezSpoTag.Services.Apple.AppleLyricsService _appleLyricsService;
    private readonly LrclibLyricsService _lrclibLyricsService;
    private readonly ISpotifyLyricsAuthProvider _spotifyAuthProvider;
    private string? _cachedGwToken;
    private DateTime _cachedGwTokenExpiry = DateTime.MinValue;
    private readonly SemaphoreSlim _musixmatchTokenGate = new(1, 1);
    private string? _cachedMusixmatchUserToken;
    private string? _cachedMusixmatchSecret;
    private DateTime _musixmatchSecretRetryAfterUtc = DateTime.MinValue;
    private const int MusixmatchSecretRetryCooldownMinutes = 10;
    private const int GwTokenTtlMinutes = 45;
    private const string DefaultSpotifyWebPlayerUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36";
    private const string AppleProvider = LyricsProviderRegistry.Apple;
    private const string DeezerProvider = LyricsProviderRegistry.Deezer;
    private const string SpotifyProvider = LyricsProviderRegistry.Spotify;
    private const string LrclibProvider = LyricsProviderRegistry.Lrclib;
    private const string MusixmatchProvider = LyricsProviderRegistry.Musixmatch;
    private const string YouLyPlusProvider = LyricsProviderRegistry.YouLyPlus;
    private const string BetterLyricsProvider = LyricsProviderRegistry.BetterLyrics;
    private static readonly string MusixmatchBaseUrl = BuildUrl("apic.musixmatch.com", "/ws/1.1/");
    private static readonly string MusixmatchWebSearchUrl = BuildUrl("www.musixmatch.com", "/search");
    private static readonly string MusixmatchUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly string DefaultPublicLyricsApiBaseUrl = BuildAuthorityUrl("lyrics.paxsenix.org");
    private const int DefaultPublicLyricsTimeoutSeconds = 10;
    private const int MinPublicLyricsTimeoutSeconds = 3;
    private const int MaxPublicLyricsTimeoutSeconds = 60;
    private const string ApplicationJson = "application/json";
    private const string LyricsClientName = "LyricsService";
    private const string TransientFailureStatus = LyricsProviderOutcome.TransientFailureStatus;
    private const string CompletedPhase = "completed";
    private const string EnhancedLrcOutput = "enhanced-lrc";
    private const string PlainTextOutput = "plain-text";
    private const string AcceptHeader = "Accept";
    private const string AcceptLanguageHeader = "Accept-Language";
    private const string DefaultAcceptLanguage = "en-US,en;q=0.9";
    private const string CookieHeader = "Cookie";
    private const string DurationPropertyName = "duration";
    private const string MusixmatchUserTokenField = "usertoken";

    /// <summary>
    /// Named client for the public Apple Music lyrics API. Its own timeout is only a backstop;
    /// the effective per-lookup budget comes from <see cref="ResolvePublicLyricsTimeout"/>.
    /// </summary>
    private const string PublicLyricsClientName = "LyricsPublicApi";

    private const string UserAgentHeader = "User-Agent";
    private const string LyricsType = "lyrics";
    private const string UnsyncedLyricsType = "unsynced-lyrics";
    private const string SyllableLyricsType = "syllable-lyrics";
    private const string TtmlLyricsType = "ttml-lyrics";
    private const string MessagePropertyName = "message";
    private const string HttpsScheme = "https";
    private static readonly string SpotifyOpenBaseUrl = BuildAuthorityUrl("open.spotify.com");
    private static readonly string SpotifyOpenRootUrl = BuildRootUrl("open.spotify.com");
    private static readonly string DeezerPipeApiUrl = BuildUrl("pipe.deezer.com", "/api/");
    private static readonly string DeezerGwUserDataUrl = BuildUrl("www.deezer.com", "/ajax/gw-light.php?method=deezer.getUserData&input=3&api_version=1.0&api_token=null");
    private static readonly string BetterLyricsApiUrl = BuildUrl("lyrics-api.boidu.dev", "/getLyrics");
    private static readonly IReadOnlyList<string> DefaultLyricsProviderOrder = LyricsProviderRegistry.DefaultOrder;
    private static readonly string[] YouLyPlusServers =
    [
        "https://lyricsplus.prjktla.my.id",
        "https://lyricsplus.atomix.one",
        "https://lyricsplus.binimum.org",
        "https://lyricsplus.prjktla.workers.dev",
        "https://lyricsplus-seven.vercel.app",
        "https://lyrics-plus-backend.vercel.app"
    ];
    private static readonly string[] AppleIdentityUrlKeys =
    [
        "apple_track_id", "apple_id", "appleid", "apple", "apple_url", "source_url"
    ];
    private static readonly ConcurrentDictionary<string, CachedLyricsResult> ProviderResultCache =
        new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ProviderNegativeCache =
        new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim ProviderDiskCacheGate = new(1, 1);
    private static readonly TimeSpan ProviderResultCacheLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan ProviderNegativeCacheLifetime = TimeSpan.FromMinutes(15);
    private const string ProviderCacheVersion = "lyrics-v4";
    private sealed record CachedLyricsResult(DateTimeOffset ExpiresAt, LyricsBase Lyrics);
    private sealed record PersistedLyricsCacheEntry(
        string Version,
        DateTimeOffset ExpiresAt,
        bool IsNegative,
        LyricsSource? Lyrics);

    private static string BuildAuthorityUrl(string host)
    {
        return new UriBuilder(HttpsScheme, host).Uri.GetLeftPart(UriPartial.Authority);
    }

    private static string BuildRootUrl(string host)
    {
        return $"{BuildAuthorityUrl(host)}/";
    }

    private static string BuildUrl(string host, string pathAndQuery)
    {
        return $"{BuildAuthorityUrl(host)}{pathAndQuery}";
    }

    private readonly record struct LyricsProgressUpdate(
        string Phase,
        string? Provider,
        string? Outcome,
        string? Detail,
        bool Incomplete);

    private sealed class LyricsResolutionState
    {
        public LyricsOutputRequirements Requirements { get; set; }
        public Func<LyricsResolutionProgress, CancellationToken, ValueTask>? Progress { get; set; }
        public TimeSpan ProviderBudget { get; set; }
        public string? Arl { get; set; }
        public string? TtmlFallback { get; set; }
        public LyricsSourceFormat TtmlFallbackSourceFormat { get; set; } = LyricsSourceFormat.Unknown;
        public LyricsBase? ResolvedLyrics { get; set; }
        public LyricsCapabilityRound? CurrentRound { get; set; }
        public bool DeezerAttempted { get; set; }
        public bool DeezerMissingAuth { get; set; }
        public List<string> ProvidersAttempted { get; } = new();
        public List<LyricsProviderOutcome> ProviderOutcomes { get; } = new();
        public Dictionary<string, string> SourcesByFormat { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public LyricsService(
        ILogger<LyricsService> logger,
        IHttpClientFactory httpClientFactory,
        JwtTokenService jwtTokenService,
        AuthenticatedDeezerService authenticatedDeezerService,
        DeezSpoTag.Services.Apple.AppleLyricsService appleLyricsService,
        LrclibLyricsService lrclibLyricsService,
        ISpotifyLyricsAuthProvider spotifyAuthProvider)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _jwtTokenService = jwtTokenService;
        _authenticatedDeezerService = authenticatedDeezerService;
        _appleLyricsService = appleLyricsService;
        _lrclibLyricsService = lrclibLyricsService;
        _spotifyAuthProvider = spotifyAuthProvider;
    }

    /// <summary>
    /// Resolve lyrics for a track using current settings and authentication.
    /// </summary>
    public Task<LyricsBase?> ResolveLyricsAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken = default)
        => ResolveLyricsAsync(track, settings, providerOptions: null, cancellationToken);

    public async Task<LyricsBase?> ResolveLyricsAsync(
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        CancellationToken cancellationToken = default)
        => (await ResolveLyricsWithDetailsAsync(track, settings, providerOptions, cancellationToken)).Lyrics;

    public Task<LyricsResolutionResult> ResolveLyricsWithDetailsAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken = default)
        => ResolveLyricsWithDetailsAsync(track, settings, providerOptions: null, cancellationToken);

    public async Task<LyricsResolutionResult> ResolveLyricsWithDetailsAsync(
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        CancellationToken cancellationToken = default)
        => await ResolveLyricsWithDetailsAsync(
            track, settings, providerOptions, progress: null, cancellationToken);

    public async Task<LyricsResolutionResult> ResolveLyricsWithDetailsAsync(
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        Func<LyricsResolutionProgress, CancellationToken, ValueTask>? progress,
        CancellationToken cancellationToken = default)
    {
        return await ResolveLyricsCoreAsync(track, settings, providerOptions, progress,
            TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30), cancellationToken);
    }

    private async Task<LyricsResolutionResult> ResolveLyricsCoreAsync(
        Track track, DeezSpoTagSettings settings, LyricsProviderOptions? providerOptions,
        Func<LyricsResolutionProgress, CancellationToken, ValueTask>? progress,
        TimeSpan totalBudget, TimeSpan providerBudget, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(totalBudget);
        var plan = DescribeResolutionPlan(settings);
        if (track == null)
        {
            _logger.LogWarning("ResolveLyricsAsync called with null track");
            return EmptyResolution(plan, "Track is required");
        }

        if (!ShouldHandleLyricsBySettings(settings))
        {
            return EmptyResolution(plan, null);
        }

        var outputRequirements = ResolveOutputRequirements(settings);
        var providers = ResolveLyricsProvidersForDownload(settings, providerOptions?.PeerLyricsPath);
        var state = new LyricsResolutionState
        {
            Requirements = outputRequirements,
            Progress = progress,
            ProviderBudget = providerBudget
        };
        await ReportProgressAsync(progress, new LyricsProgressUpdate("started", null, null, null, false),
            outputRequirements, state, cancellationToken);

        var rounds = BuildCapabilityRounds(outputRequirements, providers, plan.TypeOrder);
        await ExecuteCapabilityRoundsAsync(rounds, track, settings, providerOptions, state, deadline.Token, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (deadline.IsCancellationRequested)
        {
            foreach (var unattempted in providers.Except(state.ProvidersAttempted, StringComparer.OrdinalIgnoreCase))
            {
                state.ProviderOutcomes.Add(new LyricsProviderOutcome(unattempted, TransientFailureStatus,
                    "Lyrics resolution deadline exceeded before this provider could be attempted."));
            }
        }

        return await CompleteResolutionAsync(state, plan, outputRequirements, progress, cancellationToken);
    }

    private async Task ExecuteCapabilityRoundsAsync(
        List<LyricsRoundPlan> rounds,
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        LyricsResolutionState state,
        CancellationToken deadlineToken,
        CancellationToken cancellationToken)
    {
        foreach (var round in rounds)
        {
            if (!ShouldEnterRound(round.Round, state.Requirements)
                || (round.Round == LyricsCapabilityRound.PlainText
                    && HasResolvedRichOutput(state.Requirements, state.ResolvedLyrics))
                || IsRoundSatisfied(round.Round, state.ResolvedLyrics))
            {
                continue;
            }

            state.CurrentRound = round.Round;
            await ReportProgressAsync(state.Progress, new LyricsProgressUpdate("round-started", null, null, round.Goal, false),
                state.Requirements, state, cancellationToken);
            await ExecuteRoundProvidersAsync(round, track, settings, providerOptions, state, deadlineToken, cancellationToken);
        }
    }

    private async Task ExecuteRoundProvidersAsync(
        LyricsRoundPlan round,
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        LyricsResolutionState state,
        CancellationToken deadlineToken,
        CancellationToken cancellationToken)
    {
        foreach (var provider in FilterRoundProviders(round, state.ProvidersAttempted))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadlineToken.IsCancellationRequested)
            {
                break;
            }

            state.ProvidersAttempted.Add(provider);
            await ReportProgressAsync(state.Progress, new LyricsProgressUpdate("provider-started", provider, null, null, false),
                state.Requirements, state, cancellationToken);
            var providerLyrics = await TryResolveProviderSafelyAsync(
                provider, track, settings, providerOptions, state, deadlineToken, cancellationToken);
            var providerOutcome = state.ProviderOutcomes.LastOrDefault(outcome =>
                string.Equals(outcome.Provider, provider, StringComparison.OrdinalIgnoreCase));
            if (providerLyrics == null || !providerLyrics.IsLoaded())
            {
                await ReportProgressAsync(state.Progress,
                    new LyricsProgressUpdate("provider-completed", provider, providerOutcome?.Status, providerOutcome?.Detail, false),
                    state.Requirements, state, cancellationToken);
                continue;
            }

            MergeProviderLyrics(state, providerLyrics, provider);
            await ReportProgressAsync(state.Progress,
                new LyricsProgressUpdate("provider-completed", provider, providerOutcome?.Status, providerOutcome?.Detail, false),
                state.Requirements, state, cancellationToken);

            // The round stops at its first success so the remaining providers in the tier
            // are never called. A round satisfied here may still leave later rounds needed
            // for other requested outputs, so the loop continues rather than returning.
            if (IsRoundSatisfied(round.Round, state.ResolvedLyrics))
            {
                break;
            }
        }
    }

    private async Task<LyricsResolutionResult> CompleteResolutionAsync(
        LyricsResolutionState state,
        LyricsResolutionPlan plan,
        LyricsOutputRequirements outputRequirements,
        Func<LyricsResolutionProgress, CancellationToken, ValueTask>? progress,
        CancellationToken cancellationToken)
    {
        if (state.ResolvedLyrics?.IsLoaded() == true)
        {
            if (!string.IsNullOrWhiteSpace(state.TtmlFallback) && string.IsNullOrWhiteSpace(state.ResolvedLyrics.TtmlLyrics))
            {
                state.ResolvedLyrics.TtmlLyrics = state.TtmlFallback;
                state.ResolvedLyrics.TtmlLyricsSourceFormat = state.TtmlFallbackSourceFormat;
            }

            if (ShouldReturnResolvedLyrics(state, outputRequirements, requireAllRequestedRichLyrics: false))
            {
                var completed = BuildResolutionResult(state, plan, outputRequirements, null);
                await ReportProgressAsync(progress,
                    new LyricsProgressUpdate(CompletedPhase, null, null, completed.Error, completed.Incomplete),
                    outputRequirements, state, cancellationToken);
                return completed;
            }
        }

        if (!string.IsNullOrWhiteSpace(state.TtmlFallback) && outputRequirements.WantsTtmlLyrics)
        {
            state.ResolvedLyrics = new LyricsSource
            {
                TtmlLyrics = state.TtmlFallback,
                TtmlLyricsSourceFormat = state.TtmlFallbackSourceFormat
            };
            var completed = BuildResolutionResult(state, plan, outputRequirements, null);
            await ReportProgressAsync(progress,
                new LyricsProgressUpdate(CompletedPhase, null, null, completed.Error, completed.Incomplete),
                outputRequirements, state, cancellationToken);
            return completed;
        }

        var error = state.DeezerAttempted && state.DeezerMissingAuth && string.IsNullOrEmpty(state.Arl)
            ? "No ARL available for lyrics fetching"
            : "No lyrics available from configured providers";
        state.ResolvedLyrics = LyricsNew.CreateError(error);
        var unavailable = BuildResolutionResult(state, plan, outputRequirements, error);
        await ReportProgressAsync(progress,
            new LyricsProgressUpdate(CompletedPhase, null, null, unavailable.Error, unavailable.Incomplete),
            outputRequirements, state, cancellationToken);
        return unavailable;
    }

    private static async ValueTask ReportProgressAsync(
        Func<LyricsResolutionProgress, CancellationToken, ValueTask>? callback,
        LyricsProgressUpdate update,
        LyricsOutputRequirements requirements,
        LyricsResolutionState state,
        CancellationToken cancellationToken)
    {
        if (callback == null)
        {
            return;
        }

        var progressRequirements = requirements;
        if (update.Phase != CompletedPhase
            && requirements.WantsEnhancedSynchronizedLyrics
            && state.CurrentRound is not (LyricsCapabilityRound.LineSynchronizedLrc or LyricsCapabilityRound.PlainText))
        {
            progressRequirements = requirements with { RequiresEnhancedSynchronizedLyrics = true };
        }

        var requested = DescribeRequestedOutputs(requirements).ToList();
        if (requirements.WantsEnhancedSynchronizedLyrics
            && HasResolvedLrcOutput(progressRequirements, state.ResolvedLyrics)
            && state.ResolvedLyrics is { } resolvedLyrics
            && !resolvedLyrics.HasEnhancedSynchronizedLyrics())
        {
            requested.Remove(EnhancedLrcOutput);
            requested.Add("line-lrc");
        }
        if (requirements.WantsPlainLyrics
            && requirements.WantsRichLyrics
            && !HasResolvedRichOutput(requirements, state.ResolvedLyrics)
            && (state.CurrentRound == LyricsCapabilityRound.PlainText || update.Phase == CompletedPhase))
        {
            requested.Add(PlainTextOutput);
        }
        var resolved = DescribeResolvedOutputs(progressRequirements, state.ResolvedLyrics)
            .Where(output => requested.Contains(output, StringComparer.OrdinalIgnoreCase)).ToArray();
        var remaining = requested.Except(resolved, StringComparer.OrdinalIgnoreCase).ToArray();
        var formats = DescribeResolvedFormats(progressRequirements, state.ResolvedLyrics)
            .Where(format => format != "txt" || requested.Contains(PlainTextOutput, StringComparer.OrdinalIgnoreCase)).ToArray();
        var lrcTiming = HasResolvedLrcOutput(progressRequirements, state.ResolvedLyrics)
            ? DescribeProgressLrcTiming(requirements, state.ResolvedLyrics)
            : null;
        await callback(new LyricsResolutionProgress(
            update.Phase,
            update.Provider,
            update.Outcome,
            requested,
            resolved,
            remaining,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(update.Detail),
            update.Incomplete)
        {
            LookupGoal = update.Phase == "provider-started" && state.CurrentRound is { } round
                ? DescribeRoundGoal(round)
                : null,
            ResolvedFormats = formats,
            LrcTiming = lrcTiming
        }, cancellationToken);
    }

    private static string? DescribeProgressLrcTiming(LyricsOutputRequirements requirements, LyricsBase? lyrics)
        => requirements.WantsEnhancedSynchronizedLyrics ? DescribeResolvedLrcTiming(lyrics) : "line";

    private static string? DescribeResolvedLrcTiming(LyricsBase? lyrics)
    {
        if (lyrics?.HasEnhancedSynchronizedLyrics() == true)
        {
            return "word";
        }

        return lyrics?.CanSaveLrcSidecar() == true ? "line" : null;
    }

    /// <summary>
    /// Maps whatever is resolved so far onto sidecar format tokens so the download queue can
    /// publish badges incrementally. Rich formats suppress plain text, matching the persisted
    /// artifact rules.
    /// </summary>
    private static string[] DescribeResolvedFormats(LyricsOutputRequirements requirements, LyricsBase? lyrics)
    {
        var formats = new List<string>(3);
        if (requirements.WantsTtmlLyrics && AppleLyricsService.IsWordSyncedTtml(lyrics?.TtmlLyrics))
        {
            formats.Add("ttml");
        }
        if (HasResolvedLrcOutput(requirements, lyrics))
        {
            formats.Add("lrc");
        }
        if (formats.Count == 0 && requirements.WantsPlainLyrics && !string.IsNullOrWhiteSpace(lyrics?.UnsyncedLyrics))
        {
            formats.Add("txt");
        }
        return formats.ToArray();
    }

    private static bool HasResolvedLrcOutput(LyricsOutputRequirements requirements, LyricsBase? lyrics)
        => requirements.WantsLrcLyrics
            && lyrics?.CanSaveLrcSidecar() == true
            && (!requirements.RequiresEnhancedSynchronizedLyrics || lyrics.HasEnhancedSynchronizedLyrics());

    private static bool HasResolvedRichOutput(LyricsOutputRequirements requirements, LyricsBase? lyrics)
        => HasResolvedLrcOutput(requirements, lyrics)
            || (requirements.WantsTtmlLyrics && AppleLyricsService.IsWordSyncedTtml(lyrics?.TtmlLyrics));

    private static string[] DescribeRequestedOutputs(LyricsOutputRequirements requirements)
    {
        var outputs = new List<string>(4);
        if (requirements.WantsTtmlLyrics) outputs.Add("word-ttml");
        if (requirements.WantsEnhancedSynchronizedLyrics) outputs.Add(EnhancedLrcOutput);
        else if (requirements.WantsLrcLyrics) outputs.Add("line-lrc");
        if (requirements.WantsPlainLyrics && !requirements.WantsRichLyrics) outputs.Add(PlainTextOutput);
        return outputs.ToArray();
    }

    private static string[] DescribeResolvedOutputs(LyricsOutputRequirements requirements, LyricsBase? lyrics)
    {
        var outputs = new List<string>(4);
        if (requirements.WantsTtmlLyrics && AppleLyricsService.IsWordSyncedTtml(lyrics?.TtmlLyrics)) outputs.Add("word-ttml");
        if (HasResolvedLrcOutput(requirements, lyrics))
        {
            outputs.Add(requirements.WantsEnhancedSynchronizedLyrics && lyrics!.HasEnhancedSynchronizedLyrics()
                ? EnhancedLrcOutput : "line-lrc");
        }
        if (!HasResolvedRichOutput(requirements, lyrics)
            && requirements.WantsPlainLyrics
            && !string.IsNullOrWhiteSpace(lyrics?.UnsyncedLyrics)) outputs.Add(PlainTextOutput);
        return outputs.ToArray();
    }

    public static LyricsResolutionPlan DescribeResolutionPlan(DeezSpoTagSettings settings)
    {
        var requirements = ResolveOutputRequirements(settings);
        var requested = new List<string>(4);
        if (requirements.WantsTtmlLyrics)
        {
            requested.Add("ttml");
        }
        if (requirements.WantsLrcLyrics || requirements.WantsEnhancedSynchronizedLyrics)
        {
            requested.Add("lrc");
        }
        if (!requirements.WantsRichLyrics && requirements.WantsPlainLyrics)
        {
            requested.Add("txt");
        }

        return new LyricsResolutionPlan(requested, ResolveLyricsProviders(settings), requirements.WantsPlainLyrics)
        {
            TypeOrder = LyricsSettingsPolicy.NormalizeLyricsTypeOrder(settings.LyricsTypeOrder)
        };
    }

    private static LyricsResolutionResult EmptyResolution(LyricsResolutionPlan plan, string? error)
        => new(null, plan, Array.Empty<string>(), Array.Empty<string>(),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), error);

    private static LyricsResolutionResult BuildResolutionResult(
        LyricsResolutionState state,
        LyricsResolutionPlan plan,
        LyricsOutputRequirements requirements,
        string? error)
    {
        var lyrics = state.ResolvedLyrics;
        var resolved = DescribeResolvedFormats(requirements, lyrics);

        var sources = state.SourcesByFormat
            .Where(pair => resolved.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var incomplete = IsResolutionIncomplete(state.ProviderOutcomes, requirements, lyrics);
        return new LyricsResolutionResult(
            lyrics,
            plan,
            state.ProvidersAttempted.ToArray(),
            resolved,
            sources,
            incomplete ? "Requested lyrics formats were incomplete because a provider failed operationally." : error,
            state.ProviderOutcomes.ToArray(),
            incomplete);
    }

    private async Task<LyricsBase?> TryResolveProviderSafelyAsync(
        string provider,
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        LyricsResolutionState state,
        CancellationToken cancellationToken,
        CancellationToken callerToken)
    {
        using var providerDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        providerDeadline.CancelAfter(state.ProviderBudget);
        cancellationToken = providerDeadline.Token;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var lyrics = await TryResolveProviderLyricsAsync(
                provider,
                track,
                settings,
                providerOptions,
                state,
                cancellationToken, callerToken);
            callerToken.ThrowIfCancellationRequested();
            if (lyrics != null)
            {
                lyrics.ProviderId = provider;
                lyrics.NativeSourceFormat ??= ResolveNativeSourceFormat(lyrics);
            }
            state.ProviderOutcomes.Add(new LyricsProviderOutcome(
                provider,
                ClassifyProviderOutcome(provider, lyrics, state),
                lyrics?.ErrorMessage));
            return lyrics;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            state.ProviderOutcomes.Add(new LyricsProviderOutcome(provider, TransientFailureStatus, ex.Message));
            _logger.LogWarning(
                ex,
                "Lyrics provider {Provider} timed out for track {TrackId}, advancing to next provider",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id));
            return null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            state.ProviderOutcomes.Add(new LyricsProviderOutcome(provider, "authentication-failure", ex.Message));
            _logger.LogWarning(ex, "Lyrics provider {Provider} authentication failed with HTTP {StatusCode}.", provider, (int)ex.StatusCode.Value);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.ProviderOutcomes.Add(new LyricsProviderOutcome(provider, TransientFailureStatus, ex.Message));
            _logger.LogWarning(
                ex,
                "Lyrics provider {Provider} threw an exception for track {TrackId}, advancing to next provider",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id));
            return null;
        }
        finally
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Lyrics provider {Provider} finished in {ElapsedMs} ms (budget {BudgetMs} ms).",
                    provider, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, (long)state.ProviderBudget.TotalMilliseconds);
            }
        }
    }

    private static string ClassifyProviderOutcome(
        string provider,
        LyricsBase? lyrics,
        LyricsResolutionState state)
    {
        var error = lyrics?.ErrorMessage ?? string.Empty;
        if (error.Contains("deadline", StringComparison.OrdinalIgnoreCase)) return TransientFailureStatus;
        if (lyrics?.IsLoaded() == true)
        {
            return "resolved";
        }

        if (error.Contains("identity rejected", StringComparison.OrdinalIgnoreCase))
        {
            return "identity-rejected";
        }
        if ((provider == DeezerProvider && state.DeezerMissingAuth)
            || error.Contains("auth", StringComparison.OrdinalIgnoreCase)
            || error.Contains("token", StringComparison.OrdinalIgnoreCase))
        {
            return "authentication-failure";
        }

        return "verified-unavailable";
    }

    private static bool IsResolutionIncomplete(
        IReadOnlyList<LyricsProviderOutcome> outcomes,
        LyricsOutputRequirements requirements,
        LyricsBase? lyrics)
    {
        var missingTtml = requirements.WantsTtmlLyrics
            && !AppleLyricsService.IsWordSyncedTtml(lyrics?.TtmlLyrics);
        var missingEnhanced = requirements.WantsEnhancedSynchronizedLyrics
            && lyrics?.HasEnhancedSynchronizedLyrics() != true;
        var missingLrc = requirements.WantsLrcLyrics
            && lyrics?.CanSaveLrcSidecar() != true;
        if (!missingTtml && !missingEnhanced && !missingLrc)
        {
            return false;
        }

        return HasBlockingProviderFailure(outcomes, missingTtml, missingEnhanced, missingLrc);
    }

    internal static bool HasBlockingProviderFailure(
        IReadOnlyList<LyricsProviderOutcome> outcomes,
        bool missingTtml,
        bool missingEnhanced,
        bool missingLrc)
    {
        foreach (var outcome in outcomes.Where(static outcome => outcome.IsOperationalFailure))
        {
            if (!LyricsProviderRegistry.TryGet(outcome.Provider, out var descriptor))
            {
                continue;
            }
            var supportsMissingTtml = missingTtml && (descriptor.SupportsNativeTtml || descriptor.SupportsWordSynchronized);
            if (supportsMissingTtml
                || (missingEnhanced && descriptor.SupportsWordSynchronized)
                || (missingLrc && descriptor.SupportsLineSynchronized))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveNativeSourceFormat(LyricsBase lyrics)
    {
        if (!string.IsNullOrWhiteSpace(lyrics.TtmlLyrics))
        {
            return "ttml";
        }
        if (lyrics.HasEnhancedSynchronizedLyrics())
        {
            return "word-synchronized";
        }
        if (lyrics.IsSynced())
        {
            return "line-synchronized";
        }
        return !string.IsNullOrWhiteSpace(lyrics.UnsyncedLyrics) ? "plain" : "unknown";
    }

    private readonly record struct LyricsOutputRequirements(
        bool WantsLrcLyrics,
        bool WantsEnhancedSynchronizedLyrics,
        bool RequiresEnhancedSynchronizedLyrics,
        bool WantsTtmlLyrics,
        bool WantsPlainLyrics)
    {
        public bool WantsRichLyrics => WantsLrcLyrics || WantsEnhancedSynchronizedLyrics || WantsTtmlLyrics;
    }

    /// <summary>
    /// Builds the ordered capability rounds for a resolution. Providers keep the lyrics
    /// fallback order supplied by the caller, so the configured order decides who is asked
    /// first <em>within</em> a round and never reorders the rounds themselves. Providers that
    /// cannot serve a round's goal are excluded, and rounds left without any provider are
    /// dropped so the caller never enters a round it cannot satisfy.
    /// </summary>
    private static List<LyricsRoundPlan> BuildCapabilityRounds(
        LyricsOutputRequirements requirements,
        IReadOnlyList<string> orderedProviders,
        string? typeOrder = null)
    {
        var candidates = orderedProviders
            .Where(static provider => !string.IsNullOrWhiteSpace(provider))
            .Select(static provider => provider.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // The configured type priority is the outer loop; the configured provider
        // order stays the inner loop of every round. A supplied order is normalized
        // through the shared policy so plain lyrics stay pinned last regardless of
        // their position; a null/blank order keeps the legacy declaration order so a
        // legacy caller keeps today's behavior exactly.
        var allRounds = Enum.GetValues<LyricsCapabilityRound>();
        var rounds = new List<LyricsRoundPlan>(requirements.WantsRichLyrics ? 4 : 1);
        var planned = new HashSet<LyricsCapabilityRound>();
        var effectiveTypeOrder = string.IsNullOrWhiteSpace(typeOrder)
            ? null
            : LyricsSettingsPolicy.NormalizeLyricsTypeOrder(typeOrder);
        var orderedRoundTypes = (effectiveTypeOrder ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static token => token.Trim().ToLowerInvariant())
            .Select(TypeTokenToRound)
            .Where(static round => round is not null)
            .Cast<LyricsCapabilityRound>()
            .Distinct();
        foreach (var round in orderedRoundTypes.Concat(allRounds))
        {
            if (!planned.Add(round))
            {
                continue;
            }

            var providers = candidates
                .Where(provider => LyricsProviderRegistry.TryGet(provider, out var descriptor)
                    && ProviderSupportsRound(descriptor, round))
                .ToList();
            if (providers.Count > 0)
            {
                rounds.Add(new LyricsRoundPlan(round, DescribeRoundGoal(round), providers));
            }
        }

        return rounds;
    }

    private static LyricsCapabilityRound? TypeTokenToRound(string token) => token switch
    {
        "ttml-lyrics" => LyricsCapabilityRound.NativeTtml,
        "syllable-lyrics" => LyricsCapabilityRound.WordSynchronizedLrc,
        LyricsType or "synced-lyrics" => LyricsCapabilityRound.LineSynchronizedLrc,
        "unsynced-lyrics" => LyricsCapabilityRound.PlainText,
        _ => null
    };

    /// <summary>
    /// Drops providers that an earlier round already attempted. Apple and BetterLyrics qualify for
    /// both the native-TTML and word-timed-LRC rounds, so without this a provider that already
    /// failed in round 1 would be asked again in round 2.
    /// </summary>
    private static IReadOnlyList<string> FilterRoundProviders(
        LyricsRoundPlan round,
        List<string> alreadyAttempted)
    {
        if (alreadyAttempted.Count == 0)
        {
            return round.Providers;
        }

        var attempted = new HashSet<string>(alreadyAttempted, StringComparer.OrdinalIgnoreCase);
        return round.Providers.Where(provider => !attempted.Contains(provider)).ToList();
    }

    private static bool ProviderSupportsRound(LyricsProviderDescriptor descriptor, LyricsCapabilityRound round)        => round switch
        {
            LyricsCapabilityRound.NativeTtml => descriptor.SupportsNativeTtml,
            LyricsCapabilityRound.WordSynchronizedLrc => descriptor.SupportsWordSynchronized,
            LyricsCapabilityRound.LineSynchronizedLrc => descriptor.SupportsLineSynchronized,
            LyricsCapabilityRound.PlainText => descriptor.SupportsPlain,
            _ => false
        };

    private static string DescribeRoundGoal(LyricsCapabilityRound round)
        => round switch
        {
            LyricsCapabilityRound.NativeTtml => "word-synced TTML",
            LyricsCapabilityRound.WordSynchronizedLrc => "word-timed LRC",
            LyricsCapabilityRound.LineSynchronizedLrc => "line-synced LRC",
            LyricsCapabilityRound.PlainText => "plain lyrics",
            _ => LyricsType
        };

    /// <summary>
    /// Decides whether a round still needs to run for the requested output set. The line-synced
    /// round is skipped when word timing was explicitly required, so a strict "word-enhanced"
    /// profile never silently accepts a downgraded line-synced fallback.
    /// </summary>
    private static bool ShouldEnterRound(LyricsCapabilityRound round, LyricsOutputRequirements requirements)
        => round switch
        {
            LyricsCapabilityRound.NativeTtml => requirements.WantsTtmlLyrics,
            LyricsCapabilityRound.WordSynchronizedLrc => requirements.WantsEnhancedSynchronizedLyrics,
            LyricsCapabilityRound.LineSynchronizedLrc => requirements.WantsLrcLyrics
                && !requirements.RequiresEnhancedSynchronizedLyrics,
            LyricsCapabilityRound.PlainText => requirements.WantsPlainLyrics,
            _ => false
        };

    /// <summary>
    /// Determines whether a round's goal has been met. The word-timed round is satisfied only by
    /// genuine word timings: a line-synced LRC must fall through to the line-synced round so the
    /// caller can still record which providers were consulted.
    /// </summary>
    private static bool IsRoundSatisfied(LyricsCapabilityRound round, LyricsBase? lyrics)
        => round switch
        {
            LyricsCapabilityRound.NativeTtml => AppleLyricsService.IsWordSyncedTtml(lyrics?.TtmlLyrics),
            LyricsCapabilityRound.WordSynchronizedLrc => lyrics?.HasEnhancedSynchronizedLyrics() == true,
            LyricsCapabilityRound.LineSynchronizedLrc => lyrics?.CanSaveLrcSidecar() == true,
            LyricsCapabilityRound.PlainText => !string.IsNullOrWhiteSpace(lyrics?.UnsyncedLyrics),
            _ => false
        };

    private static bool ShouldReturnResolvedLyrics(
        LyricsResolutionState state,
        LyricsOutputRequirements requirements,
        bool requireAllRequestedRichLyrics)
    {
        var lyrics = state.ResolvedLyrics;
        if (lyrics == null)
        {
            return false;
        }

        var hasTtml = DeezSpoTag.Services.Apple.AppleLyricsService.IsWordSyncedTtml(lyrics.TtmlLyrics);
        var hasEnhanced = lyrics.HasEnhancedSynchronizedLyrics();
        var hasLrc = lyrics.CanSaveLrcSidecar();
        var hasDirectLrc = hasLrc
            && lyrics.SyncedLyricsSourceFormat != LyricsSourceFormat.ConvertedFromTtml;
        if (requireAllRequestedRichLyrics && requirements.WantsTtmlLyrics && !hasTtml)
        {
            return false;
        }

        if (requireAllRequestedRichLyrics && requirements.WantsEnhancedSynchronizedLyrics && !hasEnhanced)
        {
            return false;
        }

        if (requireAllRequestedRichLyrics && requirements.WantsLrcLyrics && !hasDirectLrc)
        {
            return false;
        }

        return HasResolvedRichOutput(requirements, lyrics)
            || (requirements.WantsPlainLyrics && !string.IsNullOrWhiteSpace(lyrics.UnsyncedLyrics));
    }

    private async Task<LyricsBase?> TryResolveProviderLyricsAsync(
        string provider,
        Track track,
        DeezSpoTagSettings settings,
        LyricsProviderOptions? providerOptions,
        LyricsResolutionState state,
        CancellationToken cancellationToken, CancellationToken? callerToken = null)
    {
        return provider switch
        {
            AppleProvider => await ResolveCachedProviderLyricsAsync(
                AppleProvider,
                track,
                settings,
                () => ResolveAppleProviderLyricsAsync(track, settings, cancellationToken, callerToken)),
            DeezerProvider => await ResolveCachedProviderLyricsAsync(
                DeezerProvider,
                track,
                settings,
                () => TryResolveDeezerProviderLyricsAsync(track, state, cancellationToken)),
            SpotifyProvider => await ResolveCachedProviderLyricsAsync(
                SpotifyProvider,
                track,
                settings,
                () => ResolveLoadedLyricsOrNullAsync(
                    () => ResolveSpotifyLyricsAsync(track, cancellationToken))),
            LrclibProvider => await ResolveCachedProviderLyricsAsync(
                LrclibProvider,
                track,
                settings,
                () => ResolveLoadedLyricsOrNullAsync(
                    () => _lrclibLyricsService.ResolveLyricsAsync(
                        track,
                        BuildLrclibRequestOptions(settings, providerOptions?.Lrclib),
                        cancellationToken))),
            MusixmatchProvider => await ResolveCachedProviderLyricsAsync(
                MusixmatchProvider,
                track,
                settings,
                () => ResolveLoadedLyricsOrNullAsync(
                    () => ResolveMusixmatchLyricsAsync(track, settings, cancellationToken))),
            YouLyPlusProvider => await ResolveCachedProviderLyricsAsync(
                YouLyPlusProvider,
                track,
                settings,
                () => ResolveYouLyPlusLyricsAsync(track, settings, cancellationToken)),
            BetterLyricsProvider => await ResolveCachedProviderLyricsAsync(
                BetterLyricsProvider,
                track,
                settings,
                () => ResolveBetterLyricsAsync(track, settings, cancellationToken)),

            // Not cached. The file is already on disk beside the audio that was just downloaded, so caching it
            // would only add a second copy of something the pipeline can read directly, and a cached peer
            // lyric would outlive the file it came from.
            LyricsProviderRegistry.Peer => await ResolvePeerLyricsAsync(providerOptions?.PeerLyricsPath, cancellationToken),
            _ => LogUnknownLyricsProvider(provider)
        };
    }

    /// <summary>
    ///     Reads lyrics a Soulseek peer shipped in the same folder as the audio.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A file that was not taken, or was never fetched, is simply nothing - which is what keeps this
    ///         provider inert for every other engine and for a Soulseek download where the reader left the
    ///         setting off.
    ///     </para>
    ///     <para>
    ///         An <c>.lrc</c> is read as synchronised lyrics because that is what its timestamps mean. A
    ///         <c>.cue</c> sheet carries the same lyric block a separate file would, and is far more common in a
    ///         peer's folder, so its lines are read as plain lyrics.
    ///     </para>
    ///     <para>
    ///         A malformed or empty file yields nothing rather than an error: the configured chain runs as if
    ///         this provider had not answered, which is the right outcome for a stranger's stray file.
    ///     </para>
    /// </remarks>
    private static async Task<LyricsBase?> ResolvePeerLyricsAsync(string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string content;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        if (Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase))
        {
            // A cue sheet holds the lyric block a separate file would have carried, as plain lines. Metadata
            // lines such as TITLE and PERFORMER are not lyrics and are not taken.
            var lines = ExtractCueLyrics(content);
            if (lines.Count == 0)
            {
                return null;
            }

            return new LyricsSource
            {
                UnsyncedLyrics = string.Join(Environment.NewLine, lines),
                UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText,
                ProviderId = LyricsProviderRegistry.Peer
            };
        }

        // The same LRC parser the rest of this file already uses, so a peer file is read exactly the way a
        // provider's lyrics are rather than by a second parser that could disagree about timestamps.
        var synced = ParseLrcLines(content);
        if (synced.Count == 0)
        {
            return null;
        }

        return new LyricsSource
        {
            SyncedLyrics = synced,
            SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc,
            ProviderId = LyricsProviderRegistry.Peer
        };
    }

    /// <summary>
    ///     The lyric lines from a cue sheet, if it has any.
    /// </summary>
    /// <remarks>
    ///     A cue sheet interleaves the release's track structure with its lyric block, and the two are told
    ///     apart by the command keyword. Only <c>LYRICS</c> and the older <c>LYRIC</c> blocks are lyrics;
    ///     treating TITLE, PERFORMER or FILE as lyric text would embed a peer's file naming as song words.
    /// </remarks>
    private static List<string> ExtractCueLyrics(string content)
    {
        var lines = new List<string>();
        var insideLyrics = false;
        foreach (var line in content.Split('\n').Select(raw => raw.TrimEnd('\r')))
        {
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                insideLyrics = line.Equals("[LYRICS]", StringComparison.OrdinalIgnoreCase)
                    || line.Equals("[LYRIC]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!insideLyrics)
            {
                continue;
            }

            // Two spaces is the cue sheet's own column separator between timing and text.
            var separator = line.IndexOf("  ", StringComparison.Ordinal);
            var text = (separator >= 0 ? line[(separator + 2)..] : line).Trim();
            if (text.Length > 0)
            {
                lines.Add(text);
            }
        }

        return lines;
    }

    private static async Task<LyricsBase?> ResolveLoadedLyricsOrNullAsync(Func<Task<LyricsBase>> resolver)
    {
        LyricsBase? lyrics = await resolver();
        if (lyrics is null)
        {
            return null;
        }

        return lyrics.IsLoaded() ? lyrics : null;
    }

    private LyricsBase? LogUnknownLyricsProvider(string provider)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Unknown lyrics provider {Provider} configured in fallback order",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider));
        }
        return null;
    }

    private async Task<LyricsBase?> TryResolveDeezerProviderLyricsAsync(
        Track track,
        LyricsResolutionState state,
        CancellationToken cancellationToken)
    {
        state.DeezerAttempted = true;
        var deezerTrackId = ResolveDeezerLyricsTrackId(track);
        if (string.IsNullOrWhiteSpace(deezerTrackId))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Skipping Deezer lyrics lookup because no Deezer track id could be resolved for track {TrackId}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id));
            }
            return null;
        }

        state.Arl ??= await _authenticatedDeezerService.GetArlAsync();
        if (string.IsNullOrEmpty(state.Arl))
        {
            state.DeezerMissingAuth = true;
            _logger.LogWarning(
                "No ARL available for Deezer lyrics fetch for Deezer track id {DeezerTrackId}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(deezerTrackId));
            return null;
        }

        var sid = await _authenticatedDeezerService.GetSidAsync();
        var deezerLyrics = await GetLyricsAsync(deezerTrackId, state.Arl, sid, cancellationToken);
        return deezerLyrics.IsLoaded() ? deezerLyrics : null;
    }

    private static void MergeProviderLyrics(LyricsResolutionState state, LyricsBase providerLyrics, string provider)
    {
        var previousLines = state.ResolvedLyrics?.SyncedLyrics;
        var previousTtml = state.ResolvedLyrics?.TtmlLyrics;
        var previousTtmlFormat = state.ResolvedLyrics?.TtmlLyricsSourceFormat;
        var incomingTtml = providerLyrics.TtmlLyrics;
        var incomingTtmlFormat = providerLyrics.TtmlLyricsSourceFormat;

        if (DeezSpoTag.Services.Apple.AppleLyricsService.IsWordSyncedTtml(providerLyrics.TtmlLyrics)
            && OutranksTtml(providerLyrics.TtmlLyricsSourceFormat, state.TtmlFallback, state.TtmlFallbackSourceFormat))
        {
            state.TtmlFallback = providerLyrics.TtmlLyrics;
            state.TtmlFallbackSourceFormat = providerLyrics.TtmlLyricsSourceFormat;
        }

        if (!string.IsNullOrWhiteSpace(state.TtmlFallback)
            && OutranksTtml(state.TtmlFallbackSourceFormat, providerLyrics.TtmlLyrics, providerLyrics.TtmlLyricsSourceFormat))
        {
            providerLyrics.TtmlLyrics = state.TtmlFallback;
            providerLyrics.TtmlLyricsSourceFormat = state.TtmlFallbackSourceFormat;
        }

        if (state.ResolvedLyrics == null)
        {
            state.ResolvedLyrics = providerLyrics;
        }
        else
        {
            MergeLyricsData(state.ResolvedLyrics, providerLyrics);
        }

        var resolved = state.ResolvedLyrics;
        if (resolved.CanSaveLrcSidecar()
            && ReferenceEquals(resolved.SyncedLyrics, providerLyrics.SyncedLyrics)
            && (!ReferenceEquals(previousLines, resolved.SyncedLyrics) || !state.SourcesByFormat.ContainsKey("lrc")))
        {
            state.SourcesByFormat["lrc"] = provider;
        }
        if (AppleLyricsService.IsWordSyncedTtml(resolved.TtmlLyrics)
            && resolved.TtmlLyrics == incomingTtml
            && resolved.TtmlLyricsSourceFormat == incomingTtmlFormat
            && (previousTtml != resolved.TtmlLyrics
                || previousTtmlFormat != resolved.TtmlLyricsSourceFormat
                || !state.SourcesByFormat.ContainsKey("ttml")))
        {
            state.SourcesByFormat["ttml"] = provider;
        }
        if (!string.IsNullOrWhiteSpace(providerLyrics.UnsyncedLyrics))
        {
            state.SourcesByFormat.TryAdd("txt", provider);
        }
    }

    private static LyricsOutputRequirements ResolveOutputRequirements(DeezSpoTagSettings settings)
    {
        var selectedTypes = ParseSelectedLyricsTypes(settings);
        var timingPreference = LrcTimingModes.Normalize(settings.LrcTimingPreference, settings.PreferEnhancedLrc);
        var outputFormats = ParseLyricsOutputFormats(settings.LrcFormat);
        var wantsLrcLyrics = ShouldSaveSyncedLrc(settings);
        var wantsEnhancedSynchronizedLyrics = ShouldSaveEnhancedSynchronizedLyrics(settings);
        var requiresEnhancedSynchronizedLyrics = wantsLrcLyrics
            && (LrcTimingModes.RequiresWordTiming(timingPreference)
                || (selectedTypes.Contains(SyllableLyricsType) && !selectedTypes.Contains(LyricsType)));
        var wantsTtmlLyrics = settings.SyncedLyrics
            && selectedTypes.Contains(TtmlLyricsType)
            && outputFormats.Contains("ttml");
        var wantsPlainLyrics = settings.SaveLyrics
            && selectedTypes.Contains(UnsyncedLyricsType);
        return new LyricsOutputRequirements(
            wantsLrcLyrics,
            wantsEnhancedSynchronizedLyrics,
            requiresEnhancedSynchronizedLyrics,
            wantsTtmlLyrics,
            wantsPlainLyrics);
    }

    /// <summary>
    /// Resolves the LRCLIB request options for a call. The profile's "lrclib" platform card is the
    /// single source of truth: <see cref="DeezSpoTagSettings.Lrclib"/> is populated from
    /// <c>profile.autoTag.custom.lrclib</c> by the settings overlay, so the download pipeline and the
    /// AutoTag runner resolve the same values. Explicit provider options, when supplied, still win.
    /// </summary>
    private static LrclibLyricsService.LrclibRequestOptions BuildLrclibRequestOptions(
        DeezSpoTagSettings settings,
        LrclibLyricsProviderOptions? options)
    {
        var configured = settings.Lrclib ?? new LrclibOptions();
        return new LrclibLyricsService.LrclibRequestOptions
        {
            DurationToleranceSeconds = options?.DurationToleranceSeconds ?? configured.DurationToleranceSeconds,
            UseDurationHint = options?.UseDurationHint ?? configured.UseDurationHint,
            SearchFallback = options?.SearchFallback ?? configured.SearchFallback,
            PreferSynced = options?.PreferSynced ?? configured.PreferSynced
        };
    }

    private static void MergeLyricsData(LyricsBase target, LyricsBase candidate)
    {
        if (target == null || candidate == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(candidate.TtmlLyrics)
            && OutranksTtml(candidate.TtmlLyricsSourceFormat, target.TtmlLyrics, target.TtmlLyricsSourceFormat))
        {
            target.TtmlLyrics = candidate.TtmlLyrics;
            target.TtmlLyricsSourceFormat = candidate.TtmlLyricsSourceFormat;
        }

        var candidateIsEnhanced = candidate.HasEnhancedSynchronizedLyrics();
        var targetIsEnhanced = target.HasEnhancedSynchronizedLyrics();
        var candidateHasPreferredFormat = targetIsEnhanced == candidateIsEnhanced
            && target.SyncedLyricsSourceFormat == LyricsSourceFormat.ConvertedFromTtml
            && candidate.SyncedLyricsSourceFormat != LyricsSourceFormat.ConvertedFromTtml;
        var shouldReplaceTarget = !HasLyricsLines(target.SyncedLyrics)
            || (!targetIsEnhanced && candidateIsEnhanced)
            || candidateHasPreferredFormat;

        if (HasLyricsLines(candidate.SyncedLyrics) && shouldReplaceTarget)
        {
            target.SyncedLyrics = candidate.SyncedLyrics;
            target.SyncedLyricsSourceFormat = candidate.SyncedLyricsSourceFormat;
        }

        if (string.IsNullOrWhiteSpace(target.UnsyncedLyrics) && !string.IsNullOrWhiteSpace(candidate.UnsyncedLyrics))
        {
            target.UnsyncedLyrics = candidate.UnsyncedLyrics;
            target.UnsyncedLyricsSourceFormat = candidate.UnsyncedLyricsSourceFormat;
        }

        if (string.IsNullOrWhiteSpace(target.Writers) && !string.IsNullOrWhiteSpace(candidate.Writers))
        {
            target.Writers = candidate.Writers;
        }

        if (string.IsNullOrWhiteSpace(target.Copyright) && !string.IsNullOrWhiteSpace(candidate.Copyright))
        {
            target.Copyright = candidate.Copyright;
        }
    }

    private static bool OutranksTtml(
        LyricsSourceFormat candidateFormat,
        string? existingTtml,
        LyricsSourceFormat existingFormat)
    {
        if (string.IsNullOrWhiteSpace(existingTtml))
        {
            return true;
        }

        return RankTtmlSourceFormat(candidateFormat) > RankTtmlSourceFormat(existingFormat);
    }

    private static int RankTtmlSourceFormat(LyricsSourceFormat format)
        => format switch
        {
            LyricsSourceFormat.DownloadedTtml => 2,
            LyricsSourceFormat.SynthesizedFromWordTimings => 1,
            _ => 0
        };

    private static bool HasLyricsLines(List<SynchronizedLyric>? lyricsLines)
    {
        return lyricsLines != null && lyricsLines.Count > 0;
    }

    private static List<string> ResolveLyricsProviders(DeezSpoTagSettings settings)
    {
        return ProviderOrderResolver.Resolve(
            settings.LyricsFallbackEnabled,
            settings.LyricsFallbackOrder,
            DefaultLyricsProviderOrder,
            NormalizeLyricsProviderToken);
    }

    /// <summary>
    ///     The provider order for one download, with the peer source put first when this download has one.
    /// </summary>
    /// <remarks>
    ///     A lyrics file the peer shipped with the audio is a better answer than a fuzzy catalogue match, so
    ///     when the reader opted in and a file actually arrived it is consulted before the configured chain.
    ///     It is never in the default order and never appears here without a real file, so no other download
    ///     and no other engine can reach it.
    /// </remarks>
    private static List<string> ResolveLyricsProvidersForDownload(DeezSpoTagSettings settings, string? peerLyricsPath)
    {
        var providers = ResolveLyricsProviders(settings);
        if (string.IsNullOrWhiteSpace(peerLyricsPath) || providers.Contains(LyricsProviderRegistry.Peer, StringComparer.OrdinalIgnoreCase))
        {
            return providers;
        }

        // Inserted rather than appended, and never duplicated, so a reader who has also listed the peer
        // provider by hand keeps their own order.
        var ordered = new List<string>(providers.Count + 1) { LyricsProviderRegistry.Peer };
        ordered.AddRange(providers);
        return ordered;
    }

    private static string NormalizeLyricsProviderToken(string? provider)
        => LyricsProviderRegistry.TryNormalize(provider, out var normalized)
            ? normalized
            : (provider ?? string.Empty).Trim().ToLowerInvariant();

    private async Task<LyricsBase?> ResolveAppleProviderLyricsAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken, CancellationToken? callerToken = null)
    {
        var appleId = ResolveAppleLyricsTrackId(track);
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        LyricsBase? appleLyrics = null;
        try
        {
            appleLyrics = await _appleLyricsService.ResolveLyricsAsync(appleId, settings, cancellationToken, callerToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Authenticated Apple lyrics lookup failed for track {TrackId}, trying public fallback",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id));
        }

        var requirements = ResolveOutputRequirements(settings);
        var appleHasRequestedWordTtml = AppleLyricsService.IsWordSyncedTtml(appleLyrics?.TtmlLyrics);
        if (appleLyrics?.IsLoaded() == true
            && (!requirements.WantsTtmlLyrics || appleHasRequestedWordTtml))
        {
            return appleLyrics;
        }

        LyricsBase? fallbackLyrics;
        try
        {
            fallbackLyrics = await ResolvePaxsenixAppleLyricsByIdAsync(track, settings, cancellationToken);
        }
        catch (OperationCanceledException) when (appleLyrics?.IsLoaded() == true && !(callerToken ?? cancellationToken).IsCancellationRequested)
        {
            appleLyrics.SetErrorMessage("Apple lyrics lookup deadline exceeded; partial lyrics retained.");
            return appleLyrics;
        }
        if (fallbackLyrics?.IsLoaded() == true)
        {
            if (appleLyrics?.IsLoaded() == true)
            {
                MergeLyricsData(appleLyrics, fallbackLyrics);
                return appleLyrics;
            }
            return fallbackLyrics;
        }

        if (appleLyrics?.IsLoaded() != true && !string.IsNullOrWhiteSpace(fallbackLyrics?.ErrorMessage))
        {
            return string.IsNullOrWhiteSpace(appleLyrics?.ErrorMessage)
                ? fallbackLyrics
                : LyricsNew.CreateError($"{appleLyrics.ErrorMessage} {fallbackLyrics.ErrorMessage}");
        }
        return appleLyrics;
    }

    private static string? ResolveAppleLyricsTrackId(Track track)
    {
        var candidate = FirstNonEmpty(
            TryGetTrackUrl(track, "apple_track_id"),
            TryGetTrackUrl(track, "apple_id"),
            TryGetTrackUrl(track, AppleProvider),
            string.Equals(track.Source, AppleProvider, StringComparison.OrdinalIgnoreCase) ? track.SourceId : null);
        return AppleIdParser.Resolve(candidate, candidate);
    }

    private static string ResolvePublicLyricsApiBaseUrl(DeezSpoTagSettings settings)
    {
        var configured = settings.AppleMusic?.PublicLyricsApiUrl?.Trim();
        return string.IsNullOrWhiteSpace(configured) ? DefaultPublicLyricsApiBaseUrl : configured.TrimEnd('/');
    }

    /// <summary>
    /// Clamps the configured public API timeout into a sane band. Short by design: a stalled
    /// public host must not consume the whole budget while the remaining capability rounds wait.
    /// </summary>
    internal static TimeSpan ResolvePublicLyricsTimeout(DeezSpoTagSettings settings)
    {
        var seconds = settings.AppleMusic?.PublicLyricsTimeoutSeconds ?? DefaultPublicLyricsTimeoutSeconds;
        if (seconds <= 0)
        {
            seconds = DefaultPublicLyricsTimeoutSeconds;
        }

        return TimeSpan.FromSeconds(Math.Clamp(seconds, MinPublicLyricsTimeoutSeconds, MaxPublicLyricsTimeoutSeconds));
    }

    private async Task<LyricsBase?> ResolvePaxsenixAppleLyricsByIdAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var appleId = ResolvePaxsenixAppleTrackId(track);
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        var url = $"{ResolvePublicLyricsApiBaseUrl(settings)}/apple-music/lyrics?id={Uri.EscapeDataString(appleId)}&ttml=true";
        var body = await FetchPublicLyricsBodyAsync(
            url,
            AppleProvider,
            "Apple Music",
            ResolvePublicLyricsTimeout(settings),
            cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        if (LooksLikeRawTtml(body))
        {
            return BuildLyricsFromAppleTtml(body, settings);
        }

        if (DeezSpoTag.Services.Apple.AppleLyricsService.TryExtractPlainLyrics(body, out var plainBody))
        {
            return new LyricsSource
            {
                UnsyncedLyrics = plainBody,
                UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText
            };
        }

        try
        {
            using var payload = JsonDocument.Parse(body);
            var lyrics = ParsePaxsenixLyricsPayload(payload.RootElement, settings);
            return lyrics.IsLoaded() || !string.IsNullOrWhiteSpace(lyrics.ErrorMessage) ? lyrics : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ResolvePaxsenixAppleTrackId(Track track)
    {
        if (string.Equals(track.Source, AppleProvider, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(track.SourceId)
            && long.TryParse(track.SourceId.Trim(), out _))
        {
            return track.SourceId.Trim();
        }

        return EnumerateAppleIdentityCandidates(track)
            .Select(value => AppleIdParser.Resolve(value, value))
            .FirstOrDefault(resolved => !string.IsNullOrWhiteSpace(resolved) && long.TryParse(resolved, out _));
    }

    private static IEnumerable<string> EnumerateAppleIdentityCandidates(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.DownloadURL))
        {
            yield return track.DownloadURL;
        }

        if (track.Urls is not { Count: > 0 })
        {
            yield break;
        }

        foreach (var value in AppleIdentityUrlKeys
            .Select(key => track.Urls.TryGetValue(key, out var candidate)
                && !string.IsNullOrWhiteSpace(candidate)
                ? candidate
                : null)
            .OfType<string>())
        {
            yield return value;
        }
    }

    /// <summary>
    /// Fetches lyrics from the configured public Apple Music API. Uses a dedicated short-lived
    /// timeout so a stalled public host cannot hold up the remaining capability rounds, and logs
    /// the observed latency so the configured budget can be tuned from real measurements.
    /// </summary>
    private readonly record struct PublicLyricsFetchResult(
        string? Body,
        HttpRequestException? Failure,
        TimeSpan? RetryAfter);

    private async Task<string?> FetchPublicLyricsBodyAsync(
        string url,
        string source,
        string sourceName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var client = _httpClientFactory.CreateClient(PublicLyricsClientName);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                var result = await TryFetchPublicLyricsOnceAsync(client, url, cancellationToken, timeoutCts.Token);
                var failure = result.Failure;
                if (failure == null)
                {
                    return result.Body;
                }

                if (attempt == 3)
                {
                    throw failure;
                }

                var delay = TimeSpan.FromMilliseconds(attempt == 1 ? 250 : 500);
                if (result.RetryAfter > delay)
                {
                    delay = result.RetryAfter.Value;
                }

                var remaining = timeout - Stopwatch.GetElapsedTime(startedAt);
                if (delay >= remaining)
                {
                    throw failure;
                }

                _logger.LogDebug("Retrying public Apple lyrics for {Source} ({SourceName}); attempt {Attempt} of 3.",
                    source, sourceName, attempt + 1);
                await Task.Delay(delay, timeoutCts.Token);
            }
            throw new InvalidOperationException("Apple public lyrics attempts exhausted.");
        }
        finally
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var elapsed = Stopwatch.GetElapsedTime(startedAt);
                _logger.LogInformation("Apple public lyrics lookup for {Source} ({SourceName}) finished in {ElapsedMs} ms (budget {BudgetMs} ms).",
                    source, sourceName, (long)elapsed.TotalMilliseconds, (long)timeout.TotalMilliseconds);
            }
        }
    }

    private static async Task<PublicLyricsFetchResult> TryFetchPublicLyricsOnceAsync(
        HttpClient client,
        string url,
        CancellationToken callerToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation(UserAgentHeader, DefaultSpotifyWebPlayerUserAgent);
            request.Headers.TryAddWithoutValidation(AcceptHeader, $"{ApplicationJson}, text/plain, application/xml, text/xml");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            callerToken.ThrowIfCancellationRequested();
            if (response.IsSuccessStatusCode)
            {
                return new PublicLyricsFetchResult(await response.Content.ReadAsStringAsync(cancellationToken), null, null);
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new PublicLyricsFetchResult(null, null, null);
            }

            var failure = new HttpRequestException(
                $"Apple public lyrics request failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            if (response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
            {
                throw failure;
            }

            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (retryAfter == null && response.Headers.RetryAfter?.Date is { } retryDate)
            {
                retryAfter = retryDate - DateTimeOffset.UtcNow;
            }

            return new PublicLyricsFetchResult(null, failure, retryAfter);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == null)
        {
            return new PublicLyricsFetchResult(
                null,
                new HttpRequestException("Apple public lyrics transport request failed.", ex),
                null);
        }
    }

    private static LyricsSource ParsePaxsenixLyricsPayload(
        JsonElement root,
        DeezSpoTagSettings? settings = null)
    {
        var lyrics = new LyricsSource();
        string? timingError = null;
        if (TryFindStringByName(root, IsTtmlPropertyName, out var ttml)
            && LooksLikeTtml(ttml))
        {
            var ttmlLyrics = BuildLyricsFromAppleTtml(ttml, settings);
            timingError = ttmlLyrics.ErrorMessage;
            MergeLyricsData(lyrics, ttmlLyrics);
        }
        else if (!string.IsNullOrWhiteSpace(ttml)
                 && DeezSpoTag.Services.Apple.AppleLyricsService.TryExtractPlainLyrics(ttml, out var plainTtml))
        {
            lyrics.UnsyncedLyrics = plainTtml;
            lyrics.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
        }

        if (TryFindStringByName(root, IsSyncedLyricsPropertyName, out var syncedText))
        {
            lyrics.SyncedLyrics = ParseLrcLines(syncedText);
            if (HasLyricsLines(lyrics.SyncedLyrics))
            {
                lyrics.SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc;
            }
        }

        if (TryFindStringByName(root, IsPlainLyricsPropertyName, out var plainText))
        {
            lyrics.UnsyncedLyrics = plainText;
            lyrics.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
        }

        if (string.IsNullOrWhiteSpace(lyrics.UnsyncedLyrics)
            && TryFindStringArrayByName(root, IsPlainLyricsPropertyName, out var plainLines))
        {
            lyrics.UnsyncedLyrics = string.Join('\n', plainLines);
            lyrics.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
        }

        if (!lyrics.IsLoaded() && !string.IsNullOrWhiteSpace(timingError))
            lyrics.SetErrorMessage(timingError);
        return lyrics;
    }

    private static LyricsSource BuildLyricsFromAppleTtml(
        string ttml,
        DeezSpoTagSettings? settings)
    {
        var lyrics = new LyricsSource();
        var kind = AppleLyricsService.ClassifyTtml(ttml);
        if (kind == AppleTtmlTimingKind.Word)
        {
            lyrics.TtmlLyrics = ttml;
            lyrics.TtmlLyricsSourceFormat = LyricsSourceFormat.DownloadedTtml;
        }

        if ((kind == AppleTtmlTimingKind.Word || settings?.SynthesizeLrcFromTtml == true)
            && kind is AppleTtmlTimingKind.Line or AppleTtmlTimingKind.Word
            && AppleLyricsService.TryConvertTtmlToSynchronizedLyrics(ttml, out var synchronizedLyrics))
        {
            lyrics.SyncedLyrics = synchronizedLyrics;
            lyrics.SyncedLyricsSourceFormat = LyricsSourceFormat.ConvertedFromTtml;
        }

        if (kind == AppleTtmlTimingKind.Untimed
            && AppleLyricsService.TryExtractPlainLyrics(ttml, out var plainLyrics))
        {
            lyrics.UnsyncedLyrics = plainLyrics;
            lyrics.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
        }

        if (!lyrics.IsLoaded() && kind == AppleTtmlTimingKind.Line)
            lyrics.SetErrorMessage("Apple lyrics returned line timing; word-synced TTML is unavailable.");
        return lyrics;
    }

    private static bool TryFindStringByName(JsonElement element, Func<string, bool> namePredicate, out string value)
    {
        value = string.Empty;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (namePredicate(property.Name) && property.Value.ValueKind == JsonValueKind.String)
                    {
                        value = property.Value.GetString() ?? string.Empty;
                        return !string.IsNullOrWhiteSpace(value);
                    }
                    if (TryFindStringByName(property.Value, namePredicate, out value))
                    {
                        return true;
                    }
                }
                break;
            case JsonValueKind.Array:
                return TryFindStringInArray(element, namePredicate, out value);
        }

        return false;
    }

    private static bool TryFindStringInArray(JsonElement element, Func<string, bool> namePredicate, out string value)
    {
        value = string.Empty;
        var items = element.EnumerateArray();
        while (items.MoveNext())
        {
            if (TryFindStringByName(items.Current, namePredicate, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindStringArrayByName(JsonElement element, Func<string, bool> namePredicate, out List<string> values)
    {
        values = new List<string>();
        if (element.ValueKind == JsonValueKind.Object)
        {
            return TryFindStringArrayInObject(element, namePredicate, out values);
        }
        if (element.ValueKind == JsonValueKind.Array)
        {
            return TryFindStringArrayInArray(element, namePredicate, out values);
        }

        return false;
    }

    private static bool TryFindStringArrayInObject(
        JsonElement element,
        Func<string, bool> namePredicate,
        out List<string> values)
    {
        values = new List<string>();
        foreach (var property in element.EnumerateObject())
        {
            if (namePredicate(property.Name) && property.Value.ValueKind == JsonValueKind.Array)
            {
                var lines = ReadStringArray(property.Value);
                if (lines.Count > 0)
                {
                    values = lines;
                    return true;
                }
            }
            if (TryFindStringArrayByName(property.Value, namePredicate, out values))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindStringArrayInArray(
        JsonElement element,
        Func<string, bool> namePredicate,
        out List<string> values)
    {
        values = new List<string>();
        var items = element.EnumerateArray();
        while (items.MoveNext())
        {
            if (TryFindStringArrayByName(items.Current, namePredicate, out values))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> ReadStringArray(JsonElement element)
        => element.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString())
            .OfType<string>()
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .ToList();

    private static bool IsTtmlPropertyName(string name)
    {
        var normalized = NormalizeJsonName(name);
        return normalized is "ttml" or "ttmllyrics" or "ttmlpayload" or "applettml" or "content";
    }

    private static bool IsSyncedLyricsPropertyName(string name)
    {
        var normalized = NormalizeJsonName(name);
        return normalized is "syncedlyrics" or "synced" or "lrc" or "lrclib" or "richsync";
    }

    private static bool IsPlainLyricsPropertyName(string name)
    {
        var normalized = NormalizeJsonName(name);
        return normalized is LyricsType or "plainlyrics" or "unsyncedlyrics" or "unsynced" or "text";
    }

    private static string NormalizeJsonName(string name)
        => new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool LooksLikeTtml(string value)
        => DeezSpoTag.Services.Apple.AppleLyricsService.IsTimedTtml(value);

    private static bool LooksLikeRawTtml(string value)
    {
        var trimmed = value.TrimStart();
        return LooksLikeTtml(value)
               && (trimmed.StartsWith('<')
                   || trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase));
    }

    private static List<SynchronizedLyric> ParseLrcLines(string value)
    {
        var lines = new List<SynchronizedLyric>();
        foreach (var rawLine in value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(rawLine, @"^\[(?<min>\d{1,2}):(?<sec>\d{2})(?:[.:](?<frac>\d{1,3}))?\](?<text>.*)$", RegexOptions.None, TimeSpan.FromMilliseconds(200));
            if (!match.Success)
            {
                continue;
            }

            var minutes = int.Parse(match.Groups["min"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var seconds = int.Parse(match.Groups["sec"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var fraction = match.Groups["frac"].Success ? match.Groups["frac"].Value : "0";
            var milliseconds = fraction.Length switch
            {
                1 => int.Parse(fraction, System.Globalization.CultureInfo.InvariantCulture) * 100,
                2 => int.Parse(fraction, System.Globalization.CultureInfo.InvariantCulture) * 10,
                _ => int.Parse(fraction[..Math.Min(3, fraction.Length)], System.Globalization.CultureInfo.InvariantCulture)
            };
            var offsetMs = (minutes * 60 + seconds) * 1000 + milliseconds;
            var text = match.Groups["text"].Value.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            lines.Add(new SynchronizedLyric(text, SynchronizedLyric.BuildLrcTimestamp(offsetMs), offsetMs));
        }

        return lines;
    }

    private static async Task<LyricsBase?> ResolveCachedProviderLyricsAsync(
        string provider,
        Track track,
        DeezSpoTagSettings settings,
        Func<Task<LyricsBase?>> resolver)
    {
        var cacheKey = BuildProviderCacheKey(provider, track, settings);
        if (ProviderResultCache.TryGetValue(cacheKey, out var cached)
            && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return CloneLyrics(cached.Lyrics);
        }

        ProviderResultCache.TryRemove(cacheKey, out _);
        var allowsNegativeCaching = provider is YouLyPlusProvider or BetterLyricsProvider;
        if (allowsNegativeCaching
            && ProviderNegativeCache.TryGetValue(cacheKey, out var negativeExpiry)
            && negativeExpiry > DateTimeOffset.UtcNow)
        {
            return null;
        }
        ProviderNegativeCache.TryRemove(cacheKey, out _);
        var persisted = await TryReadPersistedLyricsCacheAsync(cacheKey);
        if (persisted?.Version == ProviderCacheVersion
            && persisted.ExpiresAt > DateTimeOffset.UtcNow
            && persisted.IsNegative
            && allowsNegativeCaching)
        {
            ProviderNegativeCache[cacheKey] = persisted.ExpiresAt;
            return null;
        }
        if (persisted?.Version == ProviderCacheVersion
            && persisted.ExpiresAt > DateTimeOffset.UtcNow
            && persisted.Lyrics?.IsLoaded() == true)
        {
            ProviderResultCache[cacheKey] = new CachedLyricsResult(
                persisted.ExpiresAt,
                CloneLyrics(persisted.Lyrics));
            ProviderNegativeCache.TryRemove(cacheKey, out _);
            return CloneLyrics(persisted.Lyrics);
        }

        var lyrics = await resolver();
        // Retain partial content for this run, but do not cache an operational failure as
        // verified success (or negative availability) for subsequent downloads.
        if (lyrics?.ErrorMessage?.Contains("deadline", StringComparison.OrdinalIgnoreCase) == true) return lyrics;
        if (lyrics?.IsLoaded() == true)
        {
            var expiresAt = DateTimeOffset.UtcNow.Add(ProviderResultCacheLifetime);
            var cachedLyrics = CloneLyrics(lyrics);
            ProviderResultCache[cacheKey] = new CachedLyricsResult(expiresAt, cachedLyrics);
            ProviderNegativeCache.TryRemove(cacheKey, out _);
            await TryWritePersistedLyricsCacheAsync(
                cacheKey,
                new PersistedLyricsCacheEntry(
                    ProviderCacheVersion,
                    expiresAt,
                    false,
                    (LyricsSource)CloneLyrics(cachedLyrics)));
        }
        else if (allowsNegativeCaching)
        {
            var expiresAt = DateTimeOffset.UtcNow.Add(ProviderNegativeCacheLifetime);
            ProviderNegativeCache[cacheKey] = expiresAt;
            await TryWritePersistedLyricsCacheAsync(
                cacheKey,
                new PersistedLyricsCacheEntry(ProviderCacheVersion, expiresAt, true, null));
        }
        return lyrics;
    }

    private static async Task<PersistedLyricsCacheEntry?> TryReadPersistedLyricsCacheAsync(string cacheKey)
    {
        var path = TryResolveProviderCachePath(cacheKey);
        if (path == null || !File.Exists(path))
        {
            return null;
        }

        await ProviderDiskCacheGate.WaitAsync();
        try
        {
            await using var stream = File.OpenRead(path);
            var entry = await JsonSerializer.DeserializeAsync<PersistedLyricsCacheEntry>(stream);
            if (entry?.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                File.Delete(path);
                return null;
            }
            return entry;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
        finally
        {
            ProviderDiskCacheGate.Release();
        }
    }

    private static async Task TryWritePersistedLyricsCacheAsync(
        string cacheKey,
        PersistedLyricsCacheEntry entry)
    {
        var path = TryResolveProviderCachePath(cacheKey);
        if (path == null)
        {
            return;
        }

        await ProviderDiskCacheGate.WaitAsync();
        var temporaryPath = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using (var stream = File.Create(temporaryPath))
            {
                await JsonSerializer.SerializeAsync(stream, entry);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception cleanupEx) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(cleanupEx))
            {
                // Cache writes are best effort and must not fail lyrics lookup.
            }
        }
        finally
        {
            ProviderDiskCacheGate.Release();
        }
    }

    private static string? TryResolveProviderCachePath(string cacheKey)
    {
        try
        {
            var root = AppDataPathResolver.GetDefaultWorkersDataDir();
            return Path.Join(root, "cache", LyricsType, $"{cacheKey}.json");
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return null;
        }
    }

    private static string BuildProviderCacheKey(
        string provider,
        Track track,
        DeezSpoTagSettings settings)
    {
        var providerTrackId = ResolveProviderTrackIdForCache(provider, track);
        var identity = !string.IsNullOrWhiteSpace(providerTrackId)
            ? string.Join(
                '\u001f',
                provider,
                "provider-track-id",
                providerTrackId.Trim().ToUpperInvariant(),
                ProviderCacheVersion,
                string.Join(",", DescribeResolutionPlan(settings).RequestedFormats),
                settings.SynthesizeLrcFromTtml.ToString(CultureInfo.InvariantCulture))
            : string.Join(
                '\u001f',
                provider,
                "metadata",
                track.Title?.Trim().ToUpperInvariant(),
                ResolveMusixmatchArtist(track).Trim().ToUpperInvariant(),
                track.Album?.Title?.Trim().ToUpperInvariant(),
                track.Duration.ToString(CultureInfo.InvariantCulture),
                track.ISRC?.Trim().ToUpperInvariant(),
                ProviderCacheVersion,
                string.Join(",", DescribeResolutionPlan(settings).RequestedFormats),
                settings.SynthesizeLrcFromTtml.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static string? ResolveProviderTrackIdForCache(string provider, Track track)
    {
        return provider switch
        {
            AppleProvider => ResolveAppleLyricsTrackId(track),
            DeezerProvider => ResolveDeezerLyricsTrackId(track),
            SpotifyProvider => ResolveSpotifyLyricsTrackId(track),
            _ => null
        };
    }

    private static LyricsSource CloneLyrics(LyricsBase source)
    {
        return new LyricsSource
        {
            Id = source.Id,
            Writers = source.Writers,
            Copyright = source.Copyright,
            UnsyncedLyrics = source.UnsyncedLyrics,
            UnsyncedLyricsSourceFormat = source.UnsyncedLyricsSourceFormat,
            SyncedLyrics = source.SyncedLyrics?
                .Select(line => new SynchronizedLyric(
                    line.Text,
                    line.LrcTimestamp,
                    line.Milliseconds,
                    line.Duration)
                {
                    Agent = line.Agent,
                    IsBackground = line.IsBackground,
                    Translation = line.Translation,
                    Romanization = line.Romanization,
                    BackgroundVocals = line.BackgroundVocals,
                    Words = line.Words?
                        .Select(word => new SynchronizedLyricWord(
                            word.Text,
                            word.StartMilliseconds,
                            word.EndMilliseconds)
                        {
                            IsBackground = word.IsBackground
                        })
                        .ToList()
                })
                .ToList(),
            SyncedLyricsSourceFormat = source.SyncedLyricsSourceFormat,
            TtmlLyrics = source.TtmlLyrics,
            TtmlLyricsSourceFormat = source.TtmlLyricsSourceFormat,
            ProviderId = source.ProviderId,
            NativeSourceFormat = source.NativeSourceFormat,
            SourcePayloadHash = source.SourcePayloadHash,
            IsExplicit = source.IsExplicit
        };
    }

    private async Task<LyricsBase?> ResolveBetterLyricsAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var artist = ResolveMusixmatchArtist(track);
        if (string.IsNullOrWhiteSpace(track.Title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildLyricsProviderUri(
                BetterLyricsApiUrl,
                track,
                artist,
                ("s", track.Title),
                ("a", artist),
                ("d", track.Duration > 0 ? track.Duration.ToString(CultureInfo.InvariantCulture) : null),
                ("al", track.Album?.Title)));
        using var response = await _httpClientFactory.CreateClient(LyricsClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(body);
        if (!TryFindStringByName(document.RootElement, IsTtmlPropertyName, out var ttml)
            || !LooksLikeRawTtml(ttml))
        {
            return null;
        }

        if (!BetterLyricsTimelineMatches(ttml, track, settings))
        {
            return null;
        }

        var lyrics = BuildLyricsFromAppleTtml(ttml, settings);
        lyrics.SourcePayloadHash = ComputePayloadHash(body);
        return lyrics;
    }

    /// <summary>
    /// Confirms that a search-based BetterLyrics response describes the recording we asked about.
    ///
    /// BetterLyrics is the only lyrics provider that resolves by song + artist and then trusts the
    /// answer, so a radio edit, a live take or a same-titled track would otherwise be written to the
    /// file unchecked. The API exposes no usable match score, so this compares the length of the
    /// timed document against the track's own duration.
    ///
    /// The two directions are deliberately asymmetric — running long is normal (trailing silence,
    /// outro, fade) and is allowed up to the configured tolerance, while running short means missing
    /// verses and is rejected against a small fixed allowance. A track with no known duration, or a
    /// response with no measurable length, cannot be judged either way and is accepted, so this
    /// never fails a track it has no evidence against.
    /// </summary>
    private static bool BetterLyricsTimelineMatches(
        string ttml,
        Track track,
        DeezSpoTagSettings settings)
    {
        if (track.Duration <= 0
            || !AppleLyricsService.TryReadTtmlEndMilliseconds(ttml, out var documentEndMilliseconds))
        {
            return true;
        }

        var toleranceSeconds = Math.Clamp(
            settings.BetterLyrics?.DurationToleranceSeconds ?? 0,
            0,
            120);

        var trackMilliseconds = (long)track.Duration * 1000L;
        var endMilliseconds = (long)documentEndMilliseconds;

        if (endMilliseconds < trackMilliseconds
            - (BetterLyricsOptions.ShorterAllowanceSeconds * 1000L))
        {
            return false;
        }

        return endMilliseconds <= trackMilliseconds + (toleranceSeconds * 1000L);
    }

    private async Task<LyricsBase?> ResolveYouLyPlusLyricsAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var artist = ResolveMusixmatchArtist(track);
        if (string.IsNullOrWhiteSpace(track.Title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCancellation.CancelAfter(TimeSpan.FromSeconds(10));
        var tasks = YouLyPlusServers
            .Select(server => ResolveYouLyPlusMirrorAsync(server, track, artist, settings, linkedCancellation.Token))
            .ToList();

        while (tasks.Count > 0)
        {
            var completed = await Task.WhenAny(tasks);
            tasks.Remove(completed);
            LyricsBase? result = null;
            try
            {
                result = await completed;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Another mirror may still produce a valid result.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "YouLy+ mirror request failed");
            }

            if (result?.IsLoaded() == true)
            {
                await linkedCancellation.CancelAsync();
                return result;
            }
        }

        return null;
    }

    private async Task<LyricsBase?> ResolveYouLyPlusMirrorAsync(
        string server,
        Track track,
        string artist,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        var uri = BuildLyricsProviderUri(
            $"{server}/v2/lyrics/get",
            track,
            artist,
            ("title", track.Title),
            ("artist", artist),
            (DurationPropertyName, track.Duration > 0 ? track.Duration.ToString(CultureInfo.InvariantCulture) : null),
            ("album", track.Album?.Title),
            ("id", string.IsNullOrWhiteSpace(track.Id) ? null : track.Id),
            ("isrc", string.IsNullOrWhiteSpace(track.ISRC) ? null : track.ISRC));
        using var response = await _httpClientFactory.CreateClient(LyricsClientName)
            .GetAsync(uri, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(body);
        var lyrics = ParseYouLyPlusPayload(document.RootElement, track, artist, settings);
        if (lyrics != null)
        {
            lyrics.SourcePayloadHash = ComputePayloadHash(body);
        }
        return lyrics;
    }

    private static Uri BuildLyricsProviderUri(
        string baseUrl,
        Track track,
        string artist,
        params (string Name, string? Value)[] parameters)
    {
        var query = string.Join(
            "&",
            parameters
                .Where(parameter => !string.IsNullOrWhiteSpace(parameter.Value))
                .Select(parameter =>
                    $"{Uri.EscapeDataString(parameter.Name)}={Uri.EscapeDataString(parameter.Value!)}"));
        return new Uri($"{baseUrl}?{query}", UriKind.Absolute);
    }

    private static LyricsSource? ParseYouLyPlusPayload(
        JsonElement root,
        Track track,
        string artist,
        DeezSpoTagSettings settings)
    {
        if (!YouLyPlusIdentityMatches(root, track, artist))
        {
            return null;
        }

        var result = new LyricsSource();
        if (root.TryGetProperty(LyricsType, out var lyricsElement)
            && lyricsElement.ValueKind == JsonValueKind.Array)
        {
            result.SyncedLyrics = ParseYouLyPlusLines(lyricsElement);
            if (result.SyncedLyrics.Count > 0)
            {
                if (!YouLyPlusTimelineMatches(result.SyncedLyrics, track.Duration))
                {
                    return null;
                }
                result.SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson;
                TryApplySynthesizedWordTtml(result, settings);
            }
        }

        if (!result.IsSynced()
            && root.TryGetProperty("syncedLyrics", out var synced)
            && synced.ValueKind == JsonValueKind.String)
        {
            result.SyncedLyrics = ParseLrcLines(synced.GetString() ?? string.Empty);
            result.SyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedLrc;
        }
        if (root.TryGetProperty("plainLyrics", out var plain)
            && plain.ValueKind == JsonValueKind.String)
        {
            result.UnsyncedLyrics = plain.GetString();
            result.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
        }
        return result.IsLoaded() ? result : null;
    }

    private static bool YouLyPlusIdentityMatches(JsonElement root, Track track, string artist)
    {
        var hasTitle = root.TryGetProperty("trackName", out var returnedTitle)
            && returnedTitle.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(returnedTitle.GetString());
        var hasArtist = root.TryGetProperty("artistName", out var returnedArtist)
            && returnedArtist.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(returnedArtist.GetString());
        var titleMatches = !hasTitle || MetadataTextMatches(track.Title, returnedTitle.GetString());
        var artistMatches = !hasArtist || MetadataTextMatches(artist, returnedArtist.GetString());
        var durationMatches = !root.TryGetProperty(DurationPropertyName, out var returnedDuration)
            || !returnedDuration.TryGetDouble(out var duration)
            || track.Duration <= 0
            || Math.Abs(duration - track.Duration) <= 10;
        return titleMatches && artistMatches && durationMatches;
    }

    private static bool YouLyPlusTimelineMatches(
        List<SynchronizedLyric> lines,
        int expectedDurationSeconds)
    {
        if (lines.Count == 0)
        {
            return false;
        }

        var previousMilliseconds = -1;
        foreach (var milliseconds in lines.Select(static line => line.Milliseconds))
        {
            if (milliseconds < 0 || milliseconds < previousMilliseconds)
            {
                return false;
            }

            previousMilliseconds = milliseconds;
        }

        var finalMilliseconds = lines.Max(static (SynchronizedLyric line) =>
            Math.Max(line.Milliseconds + Math.Max(0, line.Duration),
                line.Words is { Count: > 0 } words
                    ? words.Max(static (SynchronizedLyricWord word) => word.EndMilliseconds)
                    : line.Milliseconds));
        return expectedDurationSeconds <= 0
            || finalMilliseconds <= ((long)expectedDurationSeconds + 15L) * 1000L;
    }

    private static bool MetadataTextMatches(string? expected, string? actual)
    {
        static string Normalize(string? value)
            => Regex.Replace(
                (value ?? string.Empty).ToLowerInvariant(),
                @"[^\p{L}\p{N}]+",
                " ",
                RegexOptions.None,
                TimeSpan.FromMilliseconds(200)).Trim();
        var left = Normalize(expected);
        var right = Normalize(actual);
        return left.Length > 0 && right.Length > 0
            && string.Equals(left, right, StringComparison.Ordinal);
    }

    private static List<SynchronizedLyric> ParseYouLyPlusLines(JsonElement lyricsElement)
    {
        var lines = new List<SynchronizedLyric>();
        foreach (var item in lyricsElement.EnumerateArray())
        {
            if (!item.TryGetProperty("time", out var timeElement)
                || !timeElement.TryGetInt64(out var time)
                || time < 0
                || time > int.MaxValue)
            {
                continue;
            }

            var duration = item.TryGetProperty(DurationPropertyName, out var durationElement)
                && durationElement.TryGetInt32(out var parsedDuration)
                ? Math.Max(0, parsedDuration)
                : 0;
            var words = ParseYouLyPlusWords(item);
            var lineText = item.TryGetProperty("text", out var textElement)
                ? textElement.GetString()
                : null;
            lineText ??= string.Concat(words.Select(word => word.Text));
            if (string.IsNullOrWhiteSpace(lineText))
            {
                continue;
            }
            lines.Add(new SynchronizedLyric(
                lineText,
                SynchronizedLyric.BuildLrcTimestamp((int)time),
                (int)time,
                duration)
            {
                IsBackground = words.Any(word => word.IsBackground),
                Words = words.Count > 0 ? words : null
            });
        }
        return lines;
    }

    private static List<SynchronizedLyricWord> ParseYouLyPlusWords(JsonElement item)
    {
        var words = new List<SynchronizedLyricWord>();
        if (!item.TryGetProperty("syllabus", out var syllables) || syllables.ValueKind != JsonValueKind.Array)
        {
            return words;
        }

        foreach (var syllable in syllables.EnumerateArray())
        {
            var text = syllable.TryGetProperty("text", out var wordText)
                ? wordText.GetString()
                : null;
            if (!syllable.TryGetProperty("time", out var wordTime)
                || !wordTime.TryGetInt32(out var start)
                || !syllable.TryGetProperty(DurationPropertyName, out var wordDuration)
                || !wordDuration.TryGetInt32(out var length)
                || string.IsNullOrEmpty(text)
                || length <= 0)
            {
                continue;
            }

            words.Add(new SynchronizedLyricWord(text, start, checked(start + length))
            {
                IsBackground = syllable.TryGetProperty("isBackground", out var background)
                    && background.ValueKind == JsonValueKind.True
            });
        }

        return words;
    }

    public static bool TryApplySynthesizedWordTtml(LyricsBase lyrics, DeezSpoTagSettings settings)
    {
        if (lyrics == null || !settings.SynthesizeTtmlFromLrc || !ShouldOutputTtmlBySettings(settings))
        {
            return false;
        }

        if (AppleLyricsService.IsWordSyncedTtml(lyrics.TtmlLyrics) || !lyrics.HasEnhancedSynchronizedLyrics())
        {
            return false;
        }

        var synthesized = BuildWordSynchronizedTtml(lyrics.SyncedLyrics!);
        if (string.IsNullOrWhiteSpace(synthesized) || !AppleLyricsService.IsWordSyncedTtml(synthesized))
        {
            return false;
        }

        lyrics.TtmlLyrics = synthesized;
        lyrics.TtmlLyricsSourceFormat = LyricsSourceFormat.SynthesizedFromWordTimings;
        return true;
    }

    private static string BuildWordSynchronizedTtml(IReadOnlyList<SynchronizedLyric> lines)
    {
        var builder = new StringBuilder(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><tt xmlns=\"http://www.w3.org/ns/ttml\" timing=\"Word\"><body><div>");
        foreach (var line in lines.Where(line => line.Words?.Any(word => word.IsValid()) == true))
        {
            var timedWords = line.Words!
                .Where(word => word.IsValid())
                .ToList();
            var spanTexts = ResolveTtmlSpanTexts(line.Text, timedWords);
            var end = line.Duration > 0
                ? line.Milliseconds + line.Duration
                : timedWords.Max(word => word.EndMilliseconds);
            builder.Append("<p begin=\"")
                .Append(FormatTtmlTime(line.Milliseconds))
                .Append("\" end=\"")
                .Append(FormatTtmlTime(end))
                .Append("\">");
            for (var index = 0; index < timedWords.Count; index++)
            {
                var word = timedWords[index];
                builder.Append("<span begin=\"")
                    .Append(FormatTtmlTime(word.StartMilliseconds))
                    .Append("\" end=\"")
                    .Append(FormatTtmlTime(word.EndMilliseconds))
                    .Append("\">")
                    .Append(XmlEscape(spanTexts[index]))
                    .Append("</span>");
            }
            builder.Append("</p>");
        }
        builder.Append("</div></body></tt>");
        return builder.ToString();
    }

    private static string[] ResolveTtmlSpanTexts(
        string? lineText,
        List<SynchronizedLyricWord> timedWords)
    {
        var providerTexts = timedWords
            .Select(static word => word.Text ?? string.Empty)
            .ToArray();
        if (timedWords.Count == 0 || string.IsNullOrEmpty(lineText))
        {
            return providerTexts;
        }

        var resolved = new string[timedWords.Count];
        var cursor = 0;
        for (var index = 0; index < timedWords.Count; index++)
        {
            var token = providerTexts[index].Trim();
            if (token.Length == 0)
            {
                return providerTexts;
            }

            var tokenIndex = lineText.IndexOf(token, cursor, StringComparison.Ordinal);
            if (tokenIndex < 0)
            {
                tokenIndex = lineText.IndexOf(token, cursor, StringComparison.OrdinalIgnoreCase);
            }
            if (tokenIndex < 0)
            {
                return providerTexts;
            }

            var tokenEnd = tokenIndex + token.Length;
            resolved[index] = lineText[cursor..tokenEnd];
            cursor = tokenEnd;
        }

        if (cursor < lineText.Length)
        {
            resolved[^1] += lineText[cursor..];
        }

        return resolved;
    }

    private static string FormatTtmlTime(int milliseconds)
        => TimeSpan.FromMilliseconds(Math.Max(0, milliseconds))
            .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    private static string XmlEscape(string value)
        => System.Security.SecurityElement.Escape(value) ?? string.Empty;

    private static string ComputePayloadHash(string payload)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    private async Task<LyricsBase> ResolveMusixmatchLyricsAsync(
        Track track,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(track.Title))
        {
            return LyricsNew.CreateError("Track title is required for Musixmatch lyrics");
        }

        var artist = ResolveMusixmatchArtist(track);
        if (string.IsNullOrWhiteSpace(artist))
        {
            return LyricsNew.CreateError("Track artist is required for Musixmatch lyrics");
        }

        var musixmatchOptions = settings.Musixmatch ?? new MusixmatchOptions();
        var body = await FetchMusixmatchLyricsPayloadAsync(track, track.Title, artist, musixmatchOptions, cancellationToken);
        if (body == null)
        {
            return LyricsNew.CreateError("No Musixmatch lyrics payload");
        }

        var validation = ValidateMusixmatchPayload(track, body, musixmatchOptions);
        if (!validation.IsMatch)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Rejected Musixmatch lyrics candidate for track {TrackId}: {Reason}",
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id),
                    DeezSpoTag.Core.Security.LogSanitizer.OneLine(validation.Reason));
            }

            return LyricsNew.CreateError($"Musixmatch lyrics identity rejected: {validation.Reason}");
        }

        var output = new LyricsSource();
        if (TryReadMusixmatchRichsync(body, out var richsyncLines) && richsyncLines.Count > 0)
        {
            output.SyncedLyrics = richsyncLines;
            output.SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson;
            TryApplySynthesizedWordTtml(output, settings);
            return output;
        }

        if (TryReadMusixmatchSubtitles(body, out var subtitleLines) && subtitleLines.Count > 0)
        {
            output.SyncedLyrics = subtitleLines;
            output.SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson;
            return output;
        }

        if (TryReadMusixmatchUnsynced(body, out var unsyncedLyrics))
        {
            output.UnsyncedLyrics = unsyncedLyrics;
            output.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
            return output;
        }

        return LyricsNew.CreateError("No lyrics available from Musixmatch");
    }

    private static List<KeyValuePair<string, string>> BuildMusixmatchSearchRequestFields(
        string title,
        string artist,
        string token,
        MusixmatchOptions options)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("q_track", title),
            new("q_artist", artist),
            new("page_size", Math.Clamp(options.SearchPageSize, 1, 100).ToString(CultureInfo.InvariantCulture)),
            new(MusixmatchUserTokenField, token)
        };

        // Musixmatch: f_has_lyrics=1 returns only content containing lyrics; omitting the
        // restriction returns both. Driven by the shared profile option (default true).
        if (options.RequireLyrics)
        {
            fields.Insert(2, new KeyValuePair<string, string>("f_has_lyrics", "1"));
        }

        return fields;
    }

    private static string ResolveMusixmatchArtist(Track track)
    {
        if (track.MainArtist is { Name: { Length: > 0 } mainArtistName } && !string.IsNullOrWhiteSpace(mainArtistName))
        {
            return mainArtistName;
        }

        if (track.Artists?.Count > 0)
        {
            return string.Join(", ", track.Artists.Where(static name => !string.IsNullOrWhiteSpace(name)));
        }

        if (track.Artist.TryGetValue("Main", out var mainArtists) && mainArtists.Count > 0)
        {
            return string.Join(", ", mainArtists.Where(static name => !string.IsNullOrWhiteSpace(name)));
        }

        return track.ArtistString;
    }

    private async Task<MusixmatchLyricsPayload?> FetchMusixmatchLyricsPayloadAsync(
        Track expected,
        string title,
        string artist,
        MusixmatchOptions options,
        CancellationToken cancellationToken,
        bool tokenRetryUsed = false)
    {
        var token = await EnsureMusixmatchTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        using var searchDocument = await GetMusixmatchSignedJsonAsync(
            "track.search",
            BuildMusixmatchSearchRequestFields(title, artist, token, options),
            cancellationToken);

        if (searchDocument == null)
        {
            return null;
        }

        if (IsMusixmatchAuthRejected(searchDocument))
        {
            return await RetryMusixmatchAfterAuthFailureAsync(
                expected, title, artist, options, tokenRetryUsed, null, cancellationToken);
        }

        var selectedTrack = SelectMusixmatchTrack(expected, ParseMusixmatchSearchTracks(searchDocument.RootElement), options);
        if (selectedTrack == null || selectedTrack.TrackId == null)
        {
            return null;
        }

        var trackId = selectedTrack.TrackId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var duration = ResolveMusixmatchDuration(expected, selectedTrack);
        var payload = new MusixmatchLyricsPayload { Track = selectedTrack };

        var richsyncDocument = await GetMusixmatchSignedJsonAsync(
            "track.richsync.get",
            new List<KeyValuePair<string, string>>
            {
                new("track_id", trackId),
                new(MusixmatchUserTokenField, token),
                new("f_richsync_length", duration),
                new("f_richsync_length_max_deviation", Math.Clamp(options.RichsyncMaxDeviationSeconds, 0, 60).ToString(CultureInfo.InvariantCulture))
            },
            cancellationToken);
        if (IsMusixmatchAuthRejected(richsyncDocument))
        {
            return await RetryMusixmatchAfterAuthFailureAsync(
                expected, title, artist, options, tokenRetryUsed, payload, cancellationToken);
        }

        payload.RichsyncBody = TryReadMusixmatchRichsyncBody(richsyncDocument?.RootElement);

        var subtitleDocument = await GetMusixmatchSignedJsonAsync(
            "track.subtitle.get",
            new List<KeyValuePair<string, string>>
            {
                new("track_id", trackId),
                new(MusixmatchUserTokenField, token),
                new("f_subtitle_length", duration),
                new("f_subtitle_length_max_deviation", Math.Clamp(options.SubtitleMaxDeviationSeconds, 0, 60).ToString(CultureInfo.InvariantCulture))
            },
            cancellationToken);
        if (IsMusixmatchAuthRejected(subtitleDocument))
        {
            return await RetryMusixmatchAfterAuthFailureAsync(
                expected, title, artist, options, tokenRetryUsed, payload, cancellationToken);
        }

        payload.SubtitleBody = TryReadMusixmatchSubtitleBody(subtitleDocument?.RootElement);

        var lyricsDocument = await GetMusixmatchSignedJsonAsync(
            "track.lyrics.get",
            new List<KeyValuePair<string, string>>
            {
                new("track_id", trackId),
                new(MusixmatchUserTokenField, token)
            },
            cancellationToken);
        if (IsMusixmatchAuthRejected(lyricsDocument))
        {
            return await RetryMusixmatchAfterAuthFailureAsync(
                expected, title, artist, options, tokenRetryUsed, payload, cancellationToken);
        }

        payload.LyricsBody = TryReadMusixmatchLyricsBody(lyricsDocument?.RootElement);
        return payload;
    }

    private async Task<MusixmatchLyricsPayload?> RetryMusixmatchAfterAuthFailureAsync(
        Track expected,
        string title,
        string artist,
        MusixmatchOptions options,
        bool tokenRetryUsed,
        MusixmatchLyricsPayload? payload,
        CancellationToken cancellationToken)
    {
        ClearMusixmatchAuthCache();
        if (tokenRetryUsed)
        {
            return payload;
        }

        return await FetchMusixmatchLyricsPayloadAsync(
            expected, title, artist, options, cancellationToken, tokenRetryUsed: true);
    }

    private async Task<JsonDocument?> GetMusixmatchSignedJsonAsync(
        string action,
        IReadOnlyList<KeyValuePair<string, string>> query,
        CancellationToken cancellationToken)
    {
        var secret = await GetMusixmatchSecretAsync(cancellationToken);
        if (secret is null)
        {
            return null;
        }

        var url = BuildMusixmatchSignedUrl(action, query, secret);

        using var client = _httpClientFactory.CreateClient(LyricsClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation(UserAgentHeader, MusixmatchUserAgent);
        request.Headers.TryAddWithoutValidation(AcceptHeader, "application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation(AcceptLanguageHeader, DefaultAcceptLanguage);
        request.Headers.TryAddWithoutValidation("Origin", "https://www.musixmatch.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.musixmatch.com/");

        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Musixmatch request {Action} failed with status {StatusCode}", action, response.StatusCode);
            }
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private async Task<string?> GetMusixmatchSecretAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedMusixmatchSecret))
        {
            return _cachedMusixmatchSecret;
        }

        // Musixmatch signs its web API with a rotating client token that it ships
        // in its own public JavaScript. The token is derived by scraping and
        // decoding that bundle; there is deliberately no bundled fallback because
        // any pinned value is stale as soon as Musixmatch rotates it.
        if (DateTime.UtcNow < _musixmatchSecretRetryAfterUtc)
        {
            return null;
        }

        try
        {
            using var client = _httpClientFactory.CreateClient(LyricsClientName);
            using var searchRequest = new HttpRequestMessage(HttpMethod.Get, MusixmatchWebSearchUrl);
            searchRequest.Headers.TryAddWithoutValidation(UserAgentHeader, MusixmatchUserAgent);
            searchRequest.Headers.TryAddWithoutValidation(CookieHeader, "mxm_bab=AB");
            searchRequest.Headers.TryAddWithoutValidation(AcceptHeader, "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            searchRequest.Headers.TryAddWithoutValidation(AcceptLanguageHeader, DefaultAcceptLanguage);

            using var searchResponse = await client.SendAsync(searchRequest, cancellationToken);
            searchResponse.EnsureSuccessStatusCode();
            var searchPage = await searchResponse.Content.ReadAsStringAsync(cancellationToken);
            var appJsMatch = Regex.Match(
                searchPage,
                "src=\"(?<url>[^\"]*/_next/static/chunks/pages/_app-[^\"]+\\.js)\"",
                RegexOptions.None,
                TimeSpan.FromMilliseconds(500));
            if (!appJsMatch.Success)
            {
                return DeferMusixmatchSecret();
            }

            using var jsRequest = new HttpRequestMessage(HttpMethod.Get, appJsMatch.Groups["url"].Value);
            jsRequest.Headers.TryAddWithoutValidation(UserAgentHeader, MusixmatchUserAgent);
            jsRequest.Headers.TryAddWithoutValidation(AcceptHeader, "*/*");
            jsRequest.Headers.TryAddWithoutValidation(AcceptLanguageHeader, DefaultAcceptLanguage);

            using var jsResponse = await client.SendAsync(jsRequest, cancellationToken);
            jsResponse.EnsureSuccessStatusCode();
            var jsContent = await jsResponse.Content.ReadAsStringAsync(cancellationToken);
            var secretMatch = Regex.Match(
                jsContent,
                "from\\(\\s*\"(?<secret>.*?)\"\\s*\\.split",
                RegexOptions.None,
                TimeSpan.FromMilliseconds(500));
            if (!secretMatch.Success)
            {
                return DeferMusixmatchSecret();
            }

            var encodedSecret = secretMatch.Groups["secret"].Value;
            var reversed = new string(encodedSecret.Reverse().ToArray());
            var decoded = Convert.FromBase64String(reversed);
            return CacheMusixmatchSecret(Encoding.UTF8.GetString(decoded));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Musixmatch web secret lookup failed; skipping signed requests until the next retry.");
            }
            return DeferMusixmatchSecret();
        }
    }

    private string? DeferMusixmatchSecret()
    {
        _musixmatchSecretRetryAfterUtc = DateTime.UtcNow.AddMinutes(MusixmatchSecretRetryCooldownMinutes);
        return null;
    }

    private string? CacheMusixmatchSecret(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return DeferMusixmatchSecret();
        }

        _cachedMusixmatchSecret = secret;
        return _cachedMusixmatchSecret;
    }

    private async Task<string?> EnsureMusixmatchTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_cachedMusixmatchUserToken))
        {
            return _cachedMusixmatchUserToken;
        }

        await _musixmatchTokenGate.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_cachedMusixmatchUserToken))
            {
                return _cachedMusixmatchUserToken;
            }

            using var tokenDocument = await GetMusixmatchSignedJsonAsync(
                "token.get",
                Array.Empty<KeyValuePair<string, string>>(),
                cancellationToken);
            if (tokenDocument == null || IsMusixmatchAuthRejected(tokenDocument.RootElement))
            {
                ClearMusixmatchAuthCache();
                return null;
            }

            if (!TryGetMusixmatchBody(tokenDocument.RootElement, out var body)
                || !body.TryGetProperty("user_token", out var tokenElement))
            {
                return null;
            }

            _cachedMusixmatchUserToken = tokenElement.GetString();
            return _cachedMusixmatchUserToken;
        }
        finally
        {
            _musixmatchTokenGate.Release();
        }
    }

    private void ClearMusixmatchAuthCache()
    {
        _cachedMusixmatchUserToken = null;
        _cachedMusixmatchSecret = null;
    }

    private static string BuildMusixmatchSignedUrl(string action, IReadOnlyList<KeyValuePair<string, string>> query, string secret)
    {
        var parameters = new List<KeyValuePair<string, string>>(query.Count + 2)
        {
            new("app_id", "web-desktop-app-v1.0"),
            new("format", "json")
        };
        parameters.AddRange(query.Where(static pair => !string.IsNullOrWhiteSpace(pair.Key)));

        var queryString = string.Join("&", parameters.Select(static pair =>
            pair.Key + "=" + Uri.EscapeDataString(pair.Value ?? string.Empty)));
        var unsignedUrl = MusixmatchBaseUrl + action + "?" + queryString;
        return SignMusixmatchUrl(unsignedUrl, secret);
    }

    private static string SignMusixmatchUrl(string unsignedUrl, string secret)
    {
        var normalizedUrl = unsignedUrl.Replace("%20", "+", StringComparison.Ordinal).Replace(" ", "+", StringComparison.Ordinal);
        var date = DateTimeOffset.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var message = normalizedUrl + date;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(message)));
        return normalizedUrl
            + "&signature=" + Uri.EscapeDataString(signature)
            + "&signature_protocol=sha256";
    }

    private static bool IsMusixmatchAuthRejected(JsonDocument? document)
        => document != null && IsMusixmatchAuthRejected(document.RootElement);

    private static bool IsMusixmatchAuthRejected(JsonElement root)
    {
        return TryReadMusixmatchRootStatus(root, out var statusCode)
            && (statusCode == (int)HttpStatusCode.Unauthorized || statusCode == (int)HttpStatusCode.PaymentRequired);
    }

    private static bool TryReadMusixmatchRootStatus(JsonElement root, out int statusCode)
    {
        statusCode = default;
        if (!root.TryGetProperty(MessagePropertyName, out var message)
            || !message.TryGetProperty("header", out var header)
            || !header.TryGetProperty("status_code", out var statusCodeElement)
            || statusCodeElement.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        return statusCodeElement.TryGetInt32(out statusCode);
    }

    private static bool TryGetMusixmatchBody(JsonElement root, out JsonElement body)
    {
        body = default;
        return root.TryGetProperty(MessagePropertyName, out var message)
            && message.TryGetProperty("body", out body)
            && body.ValueKind == JsonValueKind.Object;
    }

    private static IReadOnlyList<MusixmatchTrack> ParseMusixmatchSearchTracks(JsonElement root)
    {
        if (!TryGetMusixmatchBody(root, out var body)
            || !body.TryGetProperty("track_list", out var trackList)
            || trackList.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<MusixmatchTrack>();
        }

        var tracks = new List<MusixmatchTrack>();
        foreach (var item in trackList.EnumerateArray())
        {
            var track = TryDeserializeMusixmatchTrack(item);
            if (track != null)
            {
                tracks.Add(track);
            }
        }

        return tracks;
    }

    private static MusixmatchTrack? TryDeserializeMusixmatchTrack(JsonElement item)
    {
        if (!item.TryGetProperty("track", out var trackElement) || trackElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return trackElement.Deserialize<MusixmatchTrack>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MusixmatchTrack? SelectMusixmatchTrack(
        Track expected,
        IReadOnlyList<MusixmatchTrack> candidates,
        MusixmatchOptions options)
    {
        return candidates
            .Select(candidate => new
            {
                Track = candidate,
                Validation = ValidateMusixmatchTrack(expected, candidate, options),
                DurationDelta = ResolveMusixmatchDurationDelta(expected, candidate)
            })
            .Where(candidate => candidate.Validation.IsMatch)
            .OrderByDescending(candidate => candidate.Validation.Score)
            .ThenBy(candidate => candidate.DurationDelta)
            .Select(candidate => candidate.Track)
            .FirstOrDefault();
    }

    private static LyricsIdentityValidationResult ValidateMusixmatchTrack(
        Track expected,
        MusixmatchTrack track,
        MusixmatchOptions options)
    {
        return LyricsIdentityValidator.ValidateSearchCandidate(
            expected,
            new LyricsCandidateIdentity(
                MusixmatchProvider,
                track.TrackId?.ToString() ?? track.CommonTrackId?.ToString(),
                track.TrackName,
                track.ArtistName,
                track.AlbumName,
                track.TrackLength.HasValue ? (int)Math.Round(track.TrackLength.Value) : null,
                track.TrackIsrc),
            durationToleranceSeconds: Math.Clamp(options.DurationToleranceSeconds, 0, 60),
            requireArtist: true);
    }

    private static int ResolveMusixmatchDurationDelta(Track expected, MusixmatchTrack track)
    {
        if (expected.Duration <= 0 || !track.TrackLength.HasValue || track.TrackLength.Value <= 0)
        {
            return int.MaxValue;
        }

        return Math.Abs(expected.Duration - (int)Math.Round(track.TrackLength.Value));
    }

    private static string ResolveMusixmatchDuration(Track expected, MusixmatchTrack track)
    {
        var duration = track.TrackLength.HasValue && track.TrackLength.Value > 0
            ? (int)Math.Round(track.TrackLength.Value)
            : expected.Duration;
        return Math.Max(0, duration).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string? TryReadMusixmatchLyricsBody(JsonElement? root)
    {
        if (root == null
            || !TryGetMusixmatchBody(root.Value, out var body)
            || !body.TryGetProperty(LyricsType, out var lyrics)
            || lyrics.ValueKind != JsonValueKind.Object
            || !lyrics.TryGetProperty("lyrics_body", out var lyricsBodyElement)
            || lyricsBodyElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var lyricsBody = lyricsBodyElement.GetString();
        return string.IsNullOrWhiteSpace(lyricsBody) ? null : lyricsBody;
    }

    private static string? TryReadMusixmatchSubtitleBody(JsonElement? root)
    {
        if (root == null
            || !TryGetMusixmatchBody(root.Value, out var body)
            || !body.TryGetProperty("subtitle", out var subtitle)
            || subtitle.ValueKind != JsonValueKind.Object
            || !subtitle.TryGetProperty("subtitle_body", out var subtitleBodyElement)
            || subtitleBodyElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var subtitleBody = subtitleBodyElement.GetString();
        return string.IsNullOrWhiteSpace(subtitleBody) ? null : subtitleBody;
    }

    private static string? TryReadMusixmatchRichsyncBody(JsonElement? root)
    {
        if (root == null
            || !TryGetMusixmatchBody(root.Value, out var body)
            || !body.TryGetProperty("richsync", out var richsync)
            || richsync.ValueKind != JsonValueKind.Object
            || !richsync.TryGetProperty("richsync_body", out var richsyncBodyElement)
            || richsyncBodyElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var richsyncBody = richsyncBodyElement.GetString();
        return string.IsNullOrWhiteSpace(richsyncBody) ? null : richsyncBody;
    }

    private static bool TryReadMusixmatchUnsynced(MusixmatchLyricsPayload body, out string? unsyncedLyrics)
    {
        unsyncedLyrics = null;
        var lyricsBody = body.LyricsBody;
        if (string.IsNullOrWhiteSpace(lyricsBody))
        {
            return false;
        }

        if (string.Equals(lyricsBody.Trim(), "instrumental", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        unsyncedLyrics = lyricsBody;
        return true;
    }

    private static bool TryReadMusixmatchSubtitles(MusixmatchLyricsPayload body, out List<SynchronizedLyric> lines)
    {
        lines = new List<SynchronizedLyric>();
        var subtitleBody = body.SubtitleBody;
        if (string.IsNullOrWhiteSpace(subtitleBody))
        {
            return false;
        }

        foreach (var line in subtitleBody.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Length < 11 || line[0] != '[')
            {
                continue;
            }

            var closingBracketIndex = line.IndexOf(']');
            if (closingBracketIndex <= 0)
            {
                continue;
            }

            var timestampRaw = line[1..closingBracketIndex];
            if (!TryParseLrcTimestampMilliseconds(timestampRaw, out var milliseconds))
            {
                continue;
            }

            var text = line[(closingBracketIndex + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            lines.Add(new SynchronizedLyric(text, SynchronizedLyric.BuildLrcTimestamp(milliseconds), milliseconds));
        }

        return lines.Count > 0;
    }

    private static bool TryReadMusixmatchRichsync(MusixmatchLyricsPayload body, out List<SynchronizedLyric> lines)
    {
        lines = new List<SynchronizedLyric>();
        var richsyncBody = body.RichsyncBody;
        if (string.IsNullOrWhiteSpace(richsyncBody))
        {
            return false;
        }

        List<MusixmatchRichsyncLine>? richsyncLines;
        try
        {
            richsyncLines = JsonSerializer.Deserialize<List<MusixmatchRichsyncLine>>(richsyncBody);
        }
        catch (JsonException)
        {
            return false;
        }

        if (richsyncLines == null || richsyncLines.Count == 0)
        {
            return false;
        }

        foreach (var richsyncLine in richsyncLines)
        {
            if (richsyncLine.Ts < 0 || string.IsNullOrWhiteSpace(richsyncLine.Text))
            {
                continue;
            }

            var milliseconds = ConvertMusixmatchSecondsToMilliseconds(richsyncLine.Ts);
            var endMilliseconds = richsyncLine.Te > richsyncLine.Ts
                ? ConvertMusixmatchSecondsToMilliseconds(richsyncLine.Te)
                : milliseconds;
            var words = BuildMusixmatchTimedWords(richsyncLine, milliseconds, endMilliseconds);
            lines.Add(new SynchronizedLyric(
                richsyncLine.Text.Trim(),
                SynchronizedLyric.BuildLrcTimestamp(milliseconds),
                milliseconds,
                Math.Max(0, endMilliseconds - milliseconds))
            {
                Words = words.Count > 0 ? words : null
            });
        }

        return lines.Count > 0;
    }

    private static int ConvertMusixmatchSecondsToMilliseconds(double seconds)
        => (int)Math.Round(Math.Max(0d, seconds) * 1000d);

    private static List<SynchronizedLyricWord> BuildMusixmatchTimedWords(
        MusixmatchRichsyncLine richsyncLine,
        int lineStartMilliseconds,
        int lineEndMilliseconds)
    {
        var sourceWords = richsyncLine.Words?
            .Where(static word => !string.IsNullOrEmpty(word.Text) && word.Offset >= 0)
            .OrderBy(static word => word.Offset)
            .ToList();
        if (sourceWords == null || sourceWords.Count == 0)
        {
            return new List<SynchronizedLyricWord>();
        }

        var words = new List<SynchronizedLyricWord>(sourceWords.Count);
        for (var i = 0; i < sourceWords.Count; i++)
        {
            var sourceWord = sourceWords[i];
            var startMilliseconds = lineStartMilliseconds + ConvertMusixmatchSecondsToMilliseconds(sourceWord.Offset);
            var nextStartMilliseconds = i + 1 < sourceWords.Count
                ? lineStartMilliseconds + ConvertMusixmatchSecondsToMilliseconds(sourceWords[i + 1].Offset)
                : lineEndMilliseconds;
            var endMilliseconds = Math.Max(startMilliseconds + 1, nextStartMilliseconds);
            words.Add(new SynchronizedLyricWord(sourceWord.Text, startMilliseconds, endMilliseconds));
        }

        return words
            .Where(static word => !string.IsNullOrEmpty(word.Text)
                && (string.IsNullOrWhiteSpace(word.Text) || word.IsValid()))
            .ToList();
    }

    private static bool TryParseLrcTimestampMilliseconds(string value, out int milliseconds)
    {
        milliseconds = 0;
        var parts = value.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var minutes))
        {
            return false;
        }

        var secondsParts = parts[1].Split('.', StringSplitOptions.TrimEntries);
        if (secondsParts.Length != 2
            || !int.TryParse(secondsParts[0], out var seconds)
            || !int.TryParse(secondsParts[1], out var fraction))
        {
            return false;
        }

        var millisecondsFraction = secondsParts[1].Length switch
        {
            1 => fraction * 100,
            2 => fraction * 10,
            _ => int.Parse(secondsParts[1][..Math.Min(3, secondsParts[1].Length)], System.Globalization.CultureInfo.InvariantCulture)
        };

        milliseconds = (minutes * 60 * 1000) + (seconds * 1000) + millisecondsFraction;
        return true;
    }

    private static LyricsIdentityValidationResult ValidateMusixmatchPayload(
        Track expected,
        MusixmatchLyricsPayload body,
        MusixmatchOptions options)
    {
        return ValidateMusixmatchTrack(expected, body.Track, options);
    }

    private sealed class MusixmatchLyricsPayload
    {
        public required MusixmatchTrack Track { get; init; }
        public string? RichsyncBody { get; set; }
        public string? SubtitleBody { get; set; }
        public string? LyricsBody { get; set; }
    }

    private sealed class MusixmatchTrack
    {
        [JsonPropertyName("track_id")]
        public long? TrackId { get; set; }

        [JsonPropertyName("commontrack_id")]
        public long? CommonTrackId { get; set; }

        [JsonPropertyName("track_name")]
        public string? TrackName { get; set; }

        [JsonPropertyName("artist_name")]
        public string? ArtistName { get; set; }

        [JsonPropertyName("album_name")]
        public string? AlbumName { get; set; }

        [JsonPropertyName("track_length")]
        public double? TrackLength { get; set; }

        [JsonPropertyName("track_isrc")]
        public string? TrackIsrc { get; set; }
    }

    private sealed class MusixmatchRichsyncLine
    {
        [JsonPropertyName("ts")]
        public double Ts { get; set; }

        [JsonPropertyName("te")]
        public double Te { get; set; }

        [JsonPropertyName("x")]
        public string? Text { get; set; }

        [JsonPropertyName("l")]
        public List<MusixmatchRichsyncWord>? Words { get; set; }
    }

    private sealed class MusixmatchRichsyncWord
    {
        [JsonPropertyName("c")]
        public string? Text { get; set; }

        [JsonPropertyName("o")]
        public double Offset { get; set; }
    }

    private static string? ResolveDeezerLyricsTrackId(Track track)
    {
        if (TryResolveDeezerTrackIdFromTrack(track, out var deezerTrackId))
        {
            return deezerTrackId;
        }

        return null;
    }

    private static bool TryResolveDeezerTrackIdFromTrack(Track track, out string? deezerTrackId)
    {
        return TrackIdNormalization.TryResolveDeezerTrackId(track, out deezerTrackId, track.LyricsId);
    }

    private async Task<LyricsBase> ResolveSpotifyLyricsAsync(
        Track track,
        CancellationToken cancellationToken)
    {
        var spotifyTrackId = ResolveSpotifyLyricsTrackId(track);
        if (string.IsNullOrWhiteSpace(spotifyTrackId))
        {
            return CreateLyricsError("Unable to resolve Spotify track ID for lyrics.");
        }

        var authToken = await _spotifyAuthProvider.GetAccessTokenAsync(cancellationToken);
        if (authToken is null || string.IsNullOrWhiteSpace(authToken.AccessToken))
        {
            return CreateLyricsError("Spotify auth is not available for lyrics.");
        }

        foreach (var url in BuildSpotifyLyricsUrls(spotifyTrackId, authToken.Market))
        {
            var payload = await TryFetchSpotifyLyricsPayloadAsync(
                url,
                authToken.AccessToken,
                authToken.UserAgent,
                cancellationToken);
            if (payload is null)
            {
                continue;
            }

            var parsed = ParseSpotifyLyricsPayload(payload.Value);
            if (parsed.IsLoaded())
            {
                return parsed;
            }
        }

        return CreateLyricsError($"Spotify lyrics not available for track {spotifyTrackId}.");
    }

    private static string? ResolveSpotifyLyricsTrackId(Track track)
    {
        if (TryResolveSpotifyTrackIdFromTrack(track, out var spotifyTrackId))
        {
            return spotifyTrackId;
        }

        return null;
    }

    private static bool TryResolveSpotifyTrackIdFromTrack(Track track, out string? spotifyTrackId)
    {
        return TrackIdNormalization.TryResolveSpotifyTrackId(track, out spotifyTrackId);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? TryGetTrackUrl(Track track, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || track.Urls == null)
        {
            return null;
        }

        return track.Urls.TryGetValue(key, out var value) ? value : null;
    }

    private async Task<JsonElement?> TryFetchSpotifyLyricsPayloadAsync(
        string url,
        string accessToken,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = _httpClientFactory.CreateClient(LyricsClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.ParseAdd(ApplicationJson);
            request.Headers.Referrer = new Uri(SpotifyOpenRootUrl);
            request.Headers.TryAddWithoutValidation("app-platform", "WebPlayer");
            request.Headers.TryAddWithoutValidation("origin", SpotifyOpenBaseUrl);
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                request.Headers.TryAddWithoutValidation(UserAgentHeader, userAgent);
            }

            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Spotify lyrics request failed for {Url}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(url));            }
            return null;
        }
    }

    private static LyricsSource ParseSpotifyLyricsPayload(JsonElement payload)
    {
        var lyrics = new LyricsSource();
        var source = payload;
        if (payload.TryGetProperty(LyricsType, out var nestedLyrics) &&
            nestedLyrics.ValueKind == JsonValueKind.Object)
        {
            source = nestedLyrics;
        }

        var syncType = TryReadJsonString(source, "syncType") ?? TryReadJsonString(payload, "syncType");
        var isSynced = string.Equals(syncType, "LINE_SYNCED", StringComparison.OrdinalIgnoreCase);

        if (source.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            var unsyncedLines = new List<string>();
            foreach (var line in lines.EnumerateArray())
            {
                ProcessSpotifyLyricsLine(lyrics, line, isSynced, unsyncedLines);
            }

            if (unsyncedLines.Count > 0)
            {
                lyrics.UnsyncedLyrics = string.Join('\n', unsyncedLines);
                lyrics.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
            }
        }

        if (lyrics.SyncedLyrics?.Count > 0)
        {
            lyrics.SyncedLyricsSourceFormat = LyricsSourceFormat.ProviderSyncedJson;
        }

        if (!lyrics.IsLoaded())
        {
            var plain = TryReadJsonString(source, "text");
            if (!string.IsNullOrWhiteSpace(plain))
            {
                lyrics.UnsyncedLyrics = plain;
                lyrics.UnsyncedLyricsSourceFormat = LyricsSourceFormat.DownloadedPlainText;
            }
        }

        if (!lyrics.IsLoaded())
        {
            lyrics.SetErrorMessage("Spotify lyrics payload contained no usable lines.");
        }

        return lyrics;
    }

    private static void ProcessSpotifyLyricsLine(
        LyricsSource lyrics,
        JsonElement line,
        bool isSynced,
        List<string> unsyncedLines)
    {
        if (line.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var words = ReadSpotifyLineWords(line);
        if (string.IsNullOrWhiteSpace(words))
        {
            return;
        }

        unsyncedLines.Add(words);
        if (!isSynced)
        {
            return;
        }

        var syncedLyric = BuildSyncedSpotifyLine(line, words);
        if (syncedLyric != null)
        {
            lyrics.SyncedLyrics?.Add(syncedLyric);
        }
    }

    private static string ReadSpotifyLineWords(JsonElement line)
    {
        var words = TryReadJsonString(line, "words")
            ?? TryReadJsonString(line, "text")
            ?? string.Empty;
        return words.Replace("\r", string.Empty).TrimEnd();
    }

    private static SynchronizedLyric? BuildSyncedSpotifyLine(JsonElement line, string words)
    {
        var startMs = TryParseMilliseconds(line, "startTimeMs");
        if (!startMs.HasValue || startMs.Value < 0)
        {
            return null;
        }

        var endMs = TryParseMilliseconds(line, "endTimeMs");
        var duration = endMs.HasValue && endMs.Value > startMs.Value
            ? endMs.Value - startMs.Value
            : 0;
        return new SynchronizedLyric(
            words,
            SynchronizedLyric.BuildLrcTimestamp(startMs.Value),
            startMs.Value,
            duration);
    }

    private static int? TryParseMilliseconds(JsonElement line, string property)
    {
        if (!line.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numeric))
        {
            return numeric;
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static IEnumerable<string> BuildSpotifyLyricsUrls(string spotifyTrackId, string? authenticatedMarket)
    {
        var markets = new List<string> { "from_token" };
        if (!string.IsNullOrWhiteSpace(authenticatedMarket))
        {
            var country = authenticatedMarket.Trim().ToUpperInvariant();
            if (country.Length == 2 && !markets.Contains(country, StringComparer.OrdinalIgnoreCase))
            {
                markets.Add(country);
            }
        }

        foreach (var market in markets)
        {
            yield return $"https://spclient.wg.spotify.com/color-lyrics/v2/track/{spotifyTrackId}?format=json&market={market}";
            yield return $"https://spclient.wg.spotify.com/lyrics/v1/track/{spotifyTrackId}?format=json&market={market}";
        }
    }

    private static string? TryReadJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static LyricsSource CreateLyricsError(string message)
    {
        var lyrics = new LyricsSource();
        lyrics.SetErrorMessage(message);
        return lyrics;
    }

    /// <summary>
    /// Get lyrics using refreezer's dual API approach
    /// Primary: Pipe API with GraphQL, Fallback: Legacy GW API
    /// </summary>
    public async Task<LyricsBase> GetLyricsAsync(string trackId, string arl, string? sid = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(trackId))
        {
            _logger.LogWarning("Track ID is null or empty");
            return LyricsNew.CreateError("Track ID is required");
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Fetching lyrics for track {TrackId}", trackId);        }

        // Primary: Try Pipe API with GraphQL
        LyricsBase lyricsFromPipe;
        try
        {
            lyricsFromPipe = await GetLyricsFromPipeApiAsync(trackId, arl, sid, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Pipe API failed for track {TrackId}; falling back to GW API", trackId);
            lyricsFromPipe = LyricsNew.CreateError($"Pipe API failed: {ex.Message}");
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Pipe API timed out for track {TrackId}; falling back to GW API", trackId);
            lyricsFromPipe = LyricsNew.CreateError("Pipe API timed out.");
        }

        if (lyricsFromPipe.IsLoaded())
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully fetched lyrics from Pipe API for track {TrackId}", trackId);            }
            return lyricsFromPipe;
        }

        if (!string.IsNullOrEmpty(lyricsFromPipe.ErrorMessage))
        {
            _logger.LogWarning("Pipe API failed for track {TrackId}: {Error}", trackId, lyricsFromPipe.ErrorMessage);
        }

        // Fallback: Try legacy GW API
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Falling back to GW API for track {TrackId}", trackId);        }
        var lyricsFromGw = await GetLyricsFromGwApiAsync(trackId, arl, sid, cancellationToken);

        if (lyricsFromGw.IsLoaded())
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully fetched lyrics from GW API for track {TrackId}", trackId);            }
            return lyricsFromGw;
        }

        if (!string.IsNullOrEmpty(lyricsFromGw.ErrorMessage))
        {
            _logger.LogWarning("GW API also failed for track {TrackId}: {Error}", trackId, lyricsFromGw.ErrorMessage);
        }

        // Both APIs failed, return the Pipe API error (usually more informative)
        _logger.LogError("Both Pipe API and GW API failed for track {TrackId}", trackId);
        return lyricsFromPipe;
    }

    /// <summary>
    /// Get lyrics from modern Pipe API using GraphQL
    /// </summary>
    private async Task<LyricsNew> GetLyricsFromPipeApiAsync(string trackId, string arl, string? sid, CancellationToken cancellationToken)
    {
        try
        {
            // Get JWT token for authentication
            var jwtToken = await _jwtTokenService.GetJsonWebTokenAsync(arl, sid, cancellationToken);
            if (string.IsNullOrEmpty(jwtToken))
            {
                return LyricsNew.CreateError("Failed to obtain JWT token for Pipe API");
            }

            // Create GraphQL query
            var queryString = """
                query SynchronizedTrackLyrics($trackId: String!) {
                  track(trackId: $trackId) {
                    id
                    isExplicit
                    lyrics {
                      id
                      copyright
                      text
                      writers
                      synchronizedLines {
                        lrcTimestamp
                        line
                        milliseconds
                        duration
                      }
                    }
                  }
                }
                """;

            var requestBody = new
            {
                operationName = "SynchronizedTrackLyrics",
                variables = new { trackId },
                query = queryString
            };

            using var httpClient = _httpClientFactory.CreateClient(LyricsClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, DeezerPipeApiUrl);

            // Set headers
            request.Headers.Add(UserAgentHeader, "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/96.0.4664.110 Safari/537.36");
            request.Headers.Add(AcceptHeader, "*/*");
            request.Headers.Add(AcceptLanguageHeader, DefaultAcceptLanguage);
            request.Headers.Add("Authorization", $"Bearer {jwtToken}");

            // Set cookies
            var cookieValue = $"arl={arl}";
            if (!string.IsNullOrEmpty(sid))
            {
                cookieValue += $"; sid={sid}";
            }
            request.Headers.Add(CookieHeader, cookieValue);

            // Set content
            var jsonContent = JsonSerializer.Serialize(requestBody);
            request.Content = new StringContent(jsonContent, System.Text.Encoding.UTF8, ApplicationJson);

            using var response = await httpClient.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return LyricsNew.CreateError($"Pipe API request failed with status: {response.StatusCode}");
            }

            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

            if (string.IsNullOrEmpty(responseContent))
            {
                return LyricsNew.CreateError("Empty response from Pipe API");
            }

            // Parse response
            using var jsonDoc = JsonDocument.Parse(responseContent);
            return new LyricsNew(jsonDoc.RootElement);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse Pipe API response for track {TrackId}", trackId);
            return LyricsNew.CreateError($"Failed to parse Pipe API response: {ex.Message}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "HTTP request failed for Pipe API track {TrackId}", trackId);
            return LyricsNew.CreateError($"Pipe API request failed: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Unexpected error in Pipe API for track {TrackId}", trackId);
            return LyricsNew.CreateError($"Unexpected Pipe API error: {ex.Message}");
        }
    }

    /// <summary>
    /// Get lyrics from legacy GW API as fallback
    /// </summary>
    private async Task<LyricsClassic> GetLyricsFromGwApiAsync(string trackId, string arl, string? sid, CancellationToken cancellationToken)
    {
        try
        {
            // First get track data to access lyrics - EXACT PORT: Use SNG_ID like deemix
            var trackData = await CallGwApiAsync("deezer.pageTrack", $"{{\"SNG_ID\": \"{trackId}\"}}", arl, sid, cancellationToken);

            if (trackData == null)
            {
                return LyricsClassic.CreateError("Failed to get track data from GW API");
            }

            // Check if track data has lyrics
            if (trackData.HasValue && trackData.Value.TryGetProperty("results", out var resultsElement) &&
                resultsElement.TryGetProperty("LYRICS", out var lyricsElement))
            {
                return new LyricsClassic(lyricsElement);
            }

            // Try direct lyrics API call - EXACT PORT: Use SNG_ID like deemix
            var lyricsData = await CallGwApiAsync("song.getLyrics", $"{{\"SNG_ID\": \"{trackId}\"}}", arl, sid, cancellationToken);

            if (lyricsData == null)
            {
                return LyricsClassic.CreateError("No lyrics data from GW API");
            }

            if (lyricsData.HasValue && lyricsData.Value.TryGetProperty("results", out var lyricsResultsElement))
            {
                return new LyricsClassic(lyricsResultsElement);
            }

            return LyricsClassic.CreateError("No lyrics found in GW API response");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error in GW API lyrics fetch for track {TrackId}", trackId);
            return LyricsClassic.CreateError($"GW API error: {ex.Message}");
        }
    }

    /// <summary>
    /// Call Deezer GW API
    /// </summary>
    private async Task<JsonElement?> CallGwApiAsync(
        string method,
        string body,
        string arl,
        string? sid,
        CancellationToken cancellationToken,
        bool allowTokenRefresh = true)
    {
        try
        {
            var apiToken = await GetGwTokenAsync(arl, sid, cancellationToken);
            if (RequiresGwApiToken(method) && string.IsNullOrWhiteSpace(apiToken))
            {
                _logger.LogWarning("Unable to obtain GW token for method {Method}", method);
                return null;
            }

            var url = $"https://www.deezer.com/ajax/gw-light.php?method={method}&input=3&api_version=1.0&api_token={apiToken ?? "null"}";
            using var httpClient = _httpClientFactory.CreateClient(LyricsClientName);
            using var request = BuildGwApiRequest(url, body, arl, sid);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            var root = await ParseGwApiResponseAsync(response, cancellationToken);
            if (!root.HasValue)
            {
                return null;
            }

            var retried = allowTokenRefresh
                ? await TryRetryGwApiCallOnInvalidTokenAsync(
                    root.Value,
                    method,
                    body,
                    arl,
                    sid,
                    cancellationToken)
                : null;
            return retried ?? root;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error calling GW API method {Method}", method);
            return null;
        }
    }

    private static bool RequiresGwApiToken(string method)
    {
        return !string.Equals(method, "deezer.getUserData", StringComparison.Ordinal);
    }

    private static HttpRequestMessage BuildGwApiRequest(string url, string body, string arl, string? sid)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add(UserAgentHeader, "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/96.0.4664.110 Safari/537.36");
        request.Headers.Add(AcceptHeader, "*/*");
        request.Headers.Add(AcceptLanguageHeader, DefaultAcceptLanguage);
        request.Headers.Add(CookieHeader, BuildGwCookie(arl, sid));
        request.Content = new StringContent(body, System.Text.Encoding.UTF8, ApplicationJson);
        return request;
    }

    private static string BuildGwCookie(string arl, string? sid)
    {
        return string.IsNullOrEmpty(sid)
            ? $"arl={arl}"
            : $"arl={arl}; sid={sid}";
    }

    private async Task<JsonElement?> ParseGwApiResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("GW API request failed with status: {StatusCode}", response.StatusCode);
            return null;
        }

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrEmpty(responseContent))
        {
            return null;
        }

        using var jsonDoc = JsonDocument.Parse(responseContent);
        return jsonDoc.RootElement.Clone();
    }

    private async Task<JsonElement?> TryRetryGwApiCallOnInvalidTokenAsync(
        JsonElement root,
        string method,
        string body,
        string arl,
        string? sid,
        CancellationToken cancellationToken)
    {
        if (!IsInvalidGwTokenError(root))
        {
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("GW token invalid, refreshing token for {Method}", method);
        }

        _cachedGwToken = null;
        _cachedGwTokenExpiry = DateTime.MinValue;
        var refreshed = await GetGwTokenAsync(arl, sid, cancellationToken, forceRefresh: true);
        if (string.IsNullOrWhiteSpace(refreshed))
        {
            return null;
        }

        return await CallGwApiAsync(
            method,
            body,
            arl,
            sid,
            cancellationToken,
            allowTokenRefresh: false);
    }

    private static bool IsInvalidGwTokenError(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var errorElement) || errorElement.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        var errorText = errorElement.ToString();
        return !string.IsNullOrWhiteSpace(errorText)
               && errorText.Contains("VALID_TOKEN_REQUIRED", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> GetGwTokenAsync(string arl, string? sid, CancellationToken cancellationToken, bool forceRefresh = false)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedGwToken) && DateTime.UtcNow < _cachedGwTokenExpiry)
        {
            return _cachedGwToken;
        }

        try
        {
            using var httpClient = _httpClientFactory.CreateClient(LyricsClientName);
            var url = DeezerGwUserDataUrl;
            using var request = new HttpRequestMessage(HttpMethod.Post, url);

            request.Headers.Add(UserAgentHeader, "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/96.0.4664.110 Safari/537.36");
            request.Headers.Add(AcceptHeader, "*/*");
            request.Headers.Add(AcceptLanguageHeader, DefaultAcceptLanguage);

            var cookieValue = $"arl={arl}";
            if (!string.IsNullOrEmpty(sid))
            {
                cookieValue += $"; sid={sid}";
            }
            request.Headers.Add(CookieHeader, cookieValue);
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, ApplicationJson);

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("GW token bootstrap failed: {StatusCode}", response.StatusCode);
                return null;
            }

            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(responseContent))
            {
                return null;
            }

            using var jsonDoc = JsonDocument.Parse(responseContent);
            var root = jsonDoc.RootElement;
            if (root.TryGetProperty("results", out var results) &&
                results.TryGetProperty("checkForm", out var tokenElement))
            {
                var token = tokenElement.GetString();
                if (!string.IsNullOrWhiteSpace(token))
                {
                    _cachedGwToken = token;
                    _cachedGwTokenExpiry = DateTime.UtcNow.AddMinutes(GwTokenTtlMinutes);
                    return token;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to obtain GW token");
        }

        return null;
    }

    /// <summary>
    /// Validate and prepare lyrics for .lrc file creation
    /// Only creates .lrc files for synchronized lyrics
    /// </summary>
    public bool ShouldCreateLrcFile(LyricsBase lyrics)
    {
        if (lyrics == null)
        {
            _logger.LogDebug("No lyrics provided for LRC validation");
            return false;
        }

        if (!string.IsNullOrEmpty(lyrics.ErrorMessage))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Lyrics have error message, skipping LRC creation: {Error}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(lyrics.ErrorMessage));            }
            return false;
        }

        if (!lyrics.IsSynced())
        {
            _logger.LogDebug("Lyrics are not synchronized, skipping LRC creation");
            return false;
        }

        if (!lyrics.CanSaveLrcSidecar())
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Synchronized lyrics source format {SourceFormat} cannot be saved as LRC, skipping LRC creation",
                    lyrics.SyncedLyricsSourceFormat);
            }
            return false;
        }

        if (!HasLyricsLines(lyrics.SyncedLyrics))
        {
            _logger.LogDebug("No synchronized lyrics lines found, skipping LRC creation");
            return false;
        }

        var syncedLyrics = lyrics.SyncedLyrics!;
        var validLines = syncedLyrics.Count(l => l.IsValid());
        if (validLines < 1)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Insufficient valid synchronized lyrics lines ({Count}), skipping LRC creation", validLines);            }
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Lyrics validation passed, LRC file can be created with {Count} lines", validLines);        }
        return true;
    }

    /// <summary>
    /// Generate LRC content from lyrics with metadata
    /// </summary>
    public string GenerateLrcContent(LyricsBase lyrics, string? title = null, string? artist = null, string? album = null)
    {
        if (!ShouldCreateLrcFile(lyrics))
        {
            return string.Empty;
        }

        return lyrics.GenerateLrcContent(title, artist, album);
    }

    public string GenerateEnhancedLrcContent(LyricsBase lyrics, string? title = null, string? artist = null, string? album = null)
    {
        if (!ShouldCreateLrcFile(lyrics) || !lyrics.HasEnhancedSynchronizedLyrics())
        {
            return string.Empty;
        }

        return lyrics.GenerateEnhancedLrcContent(title, artist, album);
    }

    /// <summary>
    /// Save lyrics to file using priority implementation
    /// Priority: .lrc for synchronized lyrics, .txt for unsynchronized lyrics as fallback
    /// </summary>
    public async Task<LyricsSaveResult> SaveLyricsAsync(
        Track track,
        (string FilePath, string Filename, string ExtrasPath, string CoverPath, string ArtistPath) paths,
        DeezSpoTagSettings settings,
        Func<CancellationToken, ValueTask>? onWritePhaseStarted = null,
        CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("SaveLyricsAsync called for track {TrackId}, SaveLyrics: {SaveLyrics}, SyncedLyrics: {SyncedLyrics}",
                track.Id, settings.SaveLyrics, settings.SyncedLyrics);        }

        // Check if lyrics saving is enabled (either general lyrics or synced lyrics)
        if (!ShouldHandleLyricsBySettings(settings))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Lyrics saving disabled for track {TrackId}", track.Id);            }
            return LyricsSaveResult.Empty;
        }

        try
        {
            var lyrics = await ResolveLyricsAsync(track, settings, cancellationToken);
            if (lyrics == null)
            {
            _logger.LogWarning("Lyrics resolution returned null for track {TrackId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id));
                return LyricsSaveResult.Empty;
            }

            // The provider lookups are done: only local sidecar/embedded writes remain.
            // A caller that bounded the network wait is told to switch to its write phase
            // so a write in progress is never aborted by the fetch/verification timeout.
            if (onWritePhaseStarted != null)
            {
                await onWritePhaseStarted(cancellationToken);
            }

            return await SaveLyricsAsync(lyrics, track, paths, settings, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error saving lyrics for track {TrackId}", track.Id);
            return LyricsSaveResult.Failed;
        }
    }

    /// <summary>
    /// Save lyrics to file using already-fetched lyrics data.
    /// </summary>
    public async Task<LyricsSaveResult> SaveLyricsAsync(
        LyricsBase lyrics,
        Track track,
        (string FilePath, string Filename, string ExtrasPath, string CoverPath, string ArtistPath) paths,
        DeezSpoTagSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("SaveLyricsAsync (prefetched) called for track {TrackId}, SaveLyrics: {SaveLyrics}, SyncedLyrics: {SyncedLyrics}",
                track.Id, settings.SaveLyrics, settings.SyncedLyrics);        }

        if (!ShouldHandleLyricsBySettings(settings))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Lyrics saving disabled for track {TrackId}", track.Id);            }
            return LyricsSaveResult.Empty;
        }

        if (lyrics == null || !string.IsNullOrEmpty(lyrics.ErrorMessage))
        {
            _logger.LogWarning("Failed to fetch lyrics for track {TrackId}: {Error}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id), DeezSpoTag.Core.Security.LogSanitizer.OneLine(lyrics?.ErrorMessage ?? "Unknown error"));
            return LyricsSaveResult.Empty;
        }

        var saveState = new LyricsSaveState(paths, settings);
        var overwriteSidecar = ShouldOverwriteLyricsSidecar(settings);
        saveState.HadExistingLrc = System.IO.File.Exists(saveState.LrcPath);
        saveState.HadExistingTtml = System.IO.File.Exists(saveState.TtmlPath);
        saveState.HadExistingTxt = System.IO.File.Exists(saveState.TxtPath);

        await TrySaveLrcSidecarAsync(lyrics, track, settings, overwriteSidecar, saveState, cancellationToken);
        await TrySaveTtmlAsync(lyrics, settings, overwriteSidecar, saveState, cancellationToken);
        await TrySaveUnsyncedTxtAsync(lyrics, track, settings, overwriteSidecar, saveState, cancellationToken);
        RemoveTxtWhenRichLyricsExist(saveState);

        if (!saveState.SavedLyrics)
        {
            _logger.LogWarning("No lyrics saved for track {TrackId} - SaveLyrics: {SaveLyrics}, SyncedLyrics: {SyncedLyrics}, HasSynced: {HasSynced}, HasUnsynced: {HasUnsynced}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(track.Id), settings.SaveLyrics, settings.SyncedLyrics, lyrics.IsSynced(), !string.IsNullOrEmpty(lyrics.UnsyncedLyrics));
        }

        return CreateLyricsSaveResult(saveState);
    }

    private static LyricsSaveResult CreateLyricsSaveResult(LyricsSaveState state)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (state.HasAcceptedLrc)
        {
            AddWrittenLyricsFile(files, "lrc", state.LrcPath);
        }
        if (state.HasAcceptedTtml)
        {
            AddWrittenLyricsFile(files, "ttml", state.TtmlPath);
        }
        if (files.Count == 0 && state.PlainOutputRequested)
        {
            AddWrittenLyricsFile(files, "txt", state.TxtPath);
        }
        return files.Count == 0 ? LyricsSaveResult.Empty : new LyricsSaveResult(files);
    }

    private static void AddWrittenLyricsFile(Dictionary<string, string> files, string format, string path)
    {
        if (System.IO.File.Exists(path))
        {
            files[format] = DownloadPathResolver.NormalizeDisplayPath(path);
        }
    }

    private static bool ShouldReplaceExistingTtml(string path, string? incomingTtml)
    {
        try
        {
            if (!System.IO.File.Exists(path))
            {
                return true;
            }

            var existing = System.IO.File.ReadAllText(path);
            if (!AppleLyricsService.IsWordSyncedTtml(existing))
            {
                return true;
            }

            return AppleLyricsService.IsAppleNativeTtml(incomingTtml)
                && !AppleLyricsService.IsAppleNativeTtml(existing);
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return false;
        }
    }

    private static bool IsExistingLrcWordSynchronized(string path)
    {
        try
        {
            return System.IO.File.Exists(path)
                && DeezSpoTag.Core.Models.LrcContent.IsWordSynchronized(System.IO.File.ReadAllText(path));
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return true;
        }
    }

    private sealed class LyricsSaveState((string FilePath, string Filename, string ExtrasPath, string CoverPath, string ArtistPath) paths, DeezSpoTagSettings settings)
    {
        public string LrcPath { get; } = Path.Join(paths.FilePath, $"{paths.Filename}.lrc");
        public string TtmlPath { get; } = Path.Join(paths.FilePath, $"{paths.Filename}.ttml");
        public string TxtPath { get; } = Path.Join(paths.FilePath, $"{paths.Filename}.txt");
        private LyricsOutputRequirements Requirements { get; } = ResolveOutputRequirements(settings);
        public bool RichOutputRequested => Requirements.WantsRichLyrics;
        public bool PlainOutputRequested => Requirements.WantsPlainLyrics;
        public bool HasAcceptedLrc => Requirements.WantsLrcLyrics
            && System.IO.File.Exists(LrcPath)
            && (!Requirements.RequiresEnhancedSynchronizedLyrics || ReadExistingLrcTiming(LrcPath) == LrcTimingKind.Word);
        public bool HasAcceptedTtml => Requirements.WantsTtmlLyrics && IsWordSynchronizedTtmlFile(TtmlPath);
        public bool HadExistingLrc { get; set; }
        public bool HadExistingTtml { get; set; }
        public bool HadExistingTxt { get; set; }
        public bool SavedLyrics { get; set; }

        private static bool IsWordSynchronizedTtmlFile(string path)
        {
            if (!System.IO.File.Exists(path))
            {
                return false;
            }

            try
            {
                return AppleLyricsService.IsWordSyncedTtml(System.IO.File.ReadAllText(path));
            }
            catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                return false;
            }
        }
    }

    private async Task TrySaveLrcSidecarAsync(
        LyricsBase lyrics,
        Track track,
        DeezSpoTagSettings settings,
        bool overwriteSidecar,
        LyricsSaveState state,
        CancellationToken cancellationToken)
    {
        var wantsStandard = ShouldSaveSyncedLrc(settings);
        var wantsEnhanced = ShouldSaveEnhancedSynchronizedLyrics(settings);
        if (!wantsStandard && !wantsEnhanced)
        {
            return;
        }
        if (!lyrics.IsSynced())
        {
            return;
        }

        try
        {
            var lrcContent = GenerateLrcForSave(lyrics, track, settings, state, wantsEnhanced, out var usedEnhanced);
            if (lrcContent == null)
            {
                return;
            }

            if (!usedEnhanced
                && LrcTimingModes.ImpliesEnhanced(LrcTimingModes.Normalize(settings.LrcTimingPreference, settings.PreferEnhancedLrc))
                && state.HadExistingLrc
                && IsExistingLrcWordSynchronized(state.LrcPath))
            {
                state.SavedLyrics = true;
                return;
            }

            var upgradesToWordTiming = usedEnhanced
                && state.HadExistingLrc
                && !IsExistingLrcWordSynchronized(state.LrcPath);

            if (!overwriteSidecar && state.HadExistingLrc && !upgradesToWordTiming)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Keeping existing LRC sidecar at {LrcPath}", state.LrcPath);                }
            }
            else
            {
                await System.IO.File.WriteAllTextAsync(state.LrcPath, lrcContent, cancellationToken);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Successfully saved {Timing} synchronized lyrics to {LrcPath}{Upgrade}",
                        usedEnhanced ? "word-level" : "line-level",
                        state.LrcPath,
                        upgradesToWordTiming ? " (upgraded from line-level timing)" : string.Empty);
                }
            }
            state.SavedLyrics = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error downloading synchronized lyrics.");
        }
    }

    private string? GenerateLrcForSave(
        LyricsBase lyrics,
        Track track,
        DeezSpoTagSettings settings,
        LyricsSaveState state,
        bool wantsEnhanced,
        out bool usedEnhanced)
    {
        usedEnhanced = false;
        var timingPreference = LrcTimingModes.Normalize(settings.LrcTimingPreference, settings.PreferEnhancedLrc);
        var enhanced = wantsEnhanced
            ? GenerateEnhancedLrcContent(lyrics, track.Title, track.MainArtist?.Name, track.Album?.Title)
            : string.Empty;
        usedEnhanced = !string.IsNullOrEmpty(enhanced);
        if (timingPreference == LrcTimingModes.WordEnhanced && !usedEnhanced)
        {
            return null;
        }

        if (!usedEnhanced && !IsLyricsTypeSelected(settings, LyricsType))
        {
            return null;
        }

        var upgradingExistingLineLrc = state.HadExistingLrc
            && LrcTimingModes.ImpliesEnhanced(timingPreference)
            && ReadExistingLrcTiming(state.LrcPath) == LrcTimingKind.Line;
        if (upgradingExistingLineLrc && !usedEnhanced)
        {
            return null;
        }

        var lrcContent = usedEnhanced
            ? enhanced
            : GenerateLrcContent(lyrics, track.Title, track.MainArtist?.Name, track.Album?.Title);
        if (string.IsNullOrEmpty(lrcContent))
        {
            _logger.LogWarning("Generated LRC content is empty for track {TrackId}", track.Id);
            return null;
        }

        return lrcContent;
    }

    private static LrcTimingKind ReadExistingLrcTiming(string path)
    {
        try
        {
            return System.IO.File.Exists(path)
                ? LrcContent.ClassifyTiming(System.IO.File.ReadAllText(path))
                : LrcTimingKind.None;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            return LrcTimingKind.None;
        }
    }

    private async Task TrySaveTtmlAsync(
        LyricsBase lyrics,
        DeezSpoTagSettings settings,
        bool overwriteSidecar,
        LyricsSaveState state,
        CancellationToken cancellationToken)
    {
        TryApplySynthesizedWordTtml(lyrics, settings);
        if (!ShouldSaveTtml(settings, lyrics))
        {
            return;
        }

        try
        {
            var upgradesToWordTiming = state.HadExistingTtml
                && ShouldReplaceExistingTtml(state.TtmlPath, lyrics.TtmlLyrics);

            if (!overwriteSidecar && state.HadExistingTtml && !upgradesToWordTiming)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Keeping existing TTML sidecar at {TtmlPath}", state.TtmlPath);                }
            }
            else
            {
                await System.IO.File.WriteAllTextAsync(state.TtmlPath, lyrics.TtmlLyrics!, cancellationToken);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Successfully saved TTML lyrics to {TtmlPath}{Upgrade}",
                        state.TtmlPath,
                        upgradesToWordTiming ? " (upgraded from line-level timing)" : string.Empty);
                }
            }
            state.SavedLyrics = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error downloading TTML lyrics.");
        }
    }

    private async Task TrySaveUnsyncedTxtAsync(
        LyricsBase lyrics,
        Track track,
        DeezSpoTagSettings settings,
        bool overwriteSidecar,
        LyricsSaveState state,
        CancellationToken cancellationToken)
    {
        if (!ShouldSavePlainLyrics(settings) || string.IsNullOrEmpty(lyrics.UnsyncedLyrics))
        {
            return;
        }

        if (ShouldSkipUnsyncedTxtWrite(state))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Skipping unsynchronized lyrics for track {TrackId} because LRC or TTML exists.", track.Id);            }
            return;
        }

        await TryWriteUnsyncedTxtAsync(lyrics.UnsyncedLyrics, overwriteSidecar, state, cancellationToken);
    }

    private static bool ShouldSkipUnsyncedTxtWrite(LyricsSaveState state)
    {
        return state.RichOutputRequested && (state.HasAcceptedLrc || state.HasAcceptedTtml);
    }

    private async Task TryWriteUnsyncedTxtAsync(
        string unsyncedLyrics,
        bool overwriteSidecar,
        LyricsSaveState state,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!overwriteSidecar && state.HadExistingTxt)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Keeping existing TXT lyrics sidecar at {TxtPath}", state.TxtPath);                }
            }
            else
            {
                await System.IO.File.WriteAllTextAsync(state.TxtPath, unsyncedLyrics, cancellationToken);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Successfully saved unsynchronized lyrics to {TxtPath}", state.TxtPath);                }
            }
            state.SavedLyrics = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error downloading unsynchronized lyrics.");
        }
    }

    private void RemoveTxtWhenRichLyricsExist(LyricsSaveState state)
    {
        if (!state.RichOutputRequested
            || !(state.HasAcceptedLrc || state.HasAcceptedTtml)
            || !System.IO.File.Exists(state.TxtPath))
        {
            return;
        }

        try
        {
            System.IO.File.Delete(state.TxtPath);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Removed TXT lyrics sidecar after rich-lyrics upgrade at {TxtPath}", state.TxtPath);            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed removing TXT lyrics sidecar after upgrade at {TxtPath}", state.TxtPath);            }
        }
    }

    private static bool ShouldOverwriteLyricsSidecar(DeezSpoTagSettings settings)
    {
        var overwritePolicy = string.IsNullOrWhiteSpace(settings.OverwriteFile)
            ? "y"
            : settings.OverwriteFile.Trim().ToLowerInvariant();
        return overwritePolicy is "y" or "t";
    }

    private static bool ShouldSavePlainLyrics(DeezSpoTagSettings settings)
    {
        return IsLyricsGateEnabled(settings)
            && IsLyricsTypeSelected(settings, UnsyncedLyricsType)
            && settings.SaveLyrics;
    }

    private static bool ShouldSaveSyncedLrc(DeezSpoTagSettings settings)
    {
        var outputFormats = ParseLyricsOutputFormats(settings.LrcFormat);
        var timingPreference = LrcTimingModes.Normalize(settings.LrcTimingPreference, settings.PreferEnhancedLrc);
        var hasPlainTimedLyrics = IsLyricsTypeSelected(settings, LyricsType)
            && !LrcTimingModes.RequiresWordTiming(timingPreference);
        var hasSyllableLyrics = IsLyricsTypeSelected(settings, SyllableLyricsType)
            && LrcTimingModes.ImpliesEnhanced(timingPreference);
        var synthesizesTtml = settings.SynthesizeLrcFromTtml
            && IsLyricsTypeSelected(settings, TtmlLyricsType);
        var wantsSyncedLrc = settings.SyncedLyrics
            && IsLyricsGateEnabled(settings)
            && outputFormats.Contains("lrc");
        return wantsSyncedLrc && (hasPlainTimedLyrics || hasSyllableLyrics || synthesizesTtml);
    }

    private static bool ShouldSaveEnhancedSynchronizedLyrics(DeezSpoTagSettings settings)
    {
        var outputFormats = ParseLyricsOutputFormats(settings.LrcFormat);
        return settings.SyncedLyrics
            && LrcTimingModes.ImpliesEnhanced(
                LrcTimingModes.Normalize(settings.LrcTimingPreference, settings.PreferEnhancedLrc))
            && IsLyricsGateEnabled(settings)
            && outputFormats.Contains("lrc")
            && IsLyricsTypeSelected(settings, SyllableLyricsType);
    }

    private static bool ShouldSaveTtml(DeezSpoTagSettings settings, LyricsBase lyrics)
    {
        if (!ShouldOutputTtmlBySettings(settings))
        {
            return false;
        }

        return DeezSpoTag.Services.Apple.AppleLyricsService.IsWordSyncedTtml(lyrics?.TtmlLyrics);
    }

    private static bool ShouldOutputTtmlBySettings(DeezSpoTagSettings settings)
    {
        if (!settings.SyncedLyrics || !IsLyricsGateEnabled(settings))
        {
            return false;
        }

        return IsLyricsTypeSelected(settings, TtmlLyricsType)
            && ParseLyricsOutputFormats(settings.LrcFormat).Contains("ttml");
    }

    private static HashSet<string> ParseLyricsOutputFormats(string? value)
    {
        var formats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var normalized in NormalizeLyricsOutputFormatToken(token))
            {
                formats.Add(normalized);
            }
        }

        if (formats.Count == 0)
        {
            formats.Add("lrc");
            formats.Add("ttml");
        }

        return formats;
    }

    private static IReadOnlyList<string> NormalizeLyricsOutputFormatToken(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "lrc" => ["lrc"],
            "standard-lrc" => ["lrc"],
            "synced" => ["lrc"],
            "synced-lyrics" => ["lrc"],
            "elrc" => ["lrc"],
            EnhancedLrcOutput => ["lrc"],
            "enhanced-synchronized-lyrics" => ["lrc"],
            "enhanced-synchronised-lyrics" => ["lrc"],
            "ttml" => ["ttml"],
            "both" => ["lrc", "ttml"],
            "richlyrics" => ["lrc", "ttml"],
            "rich-lyrics" => ["lrc", "ttml"],
            LyricsType => ["lrc", "ttml"],
            "lrc+ttml" => ["lrc", "ttml"],
            "ttml+lrc" => ["lrc", "ttml"],
            "all" => ["lrc", "ttml"],
            _ => []
        };

    private static bool ShouldHandleLyricsBySettings(DeezSpoTagSettings settings)
    {
        return LyricsSettingsPolicy.CanFetchLyrics(settings);
    }

    private static bool IsLyricsGateEnabled(DeezSpoTagSettings settings)
    {
        return LyricsSettingsPolicy.IsLyricsGateEnabled(settings);
    }

    private static bool IsLyricsTypeSelected(DeezSpoTagSettings settings, string type)
    {
        return ParseSelectedLyricsTypes(settings).Contains(type);
    }

    private static HashSet<string> ParseSelectedLyricsTypes(DeezSpoTagSettings settings)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var normalized in (settings.LrcType ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Select(NormalizeLyricsTypeToken)
                     .Where(static token => !string.IsNullOrWhiteSpace(token)))
        {
            selected.Add(normalized);
        }

        if (selected.Count == 0)
        {
            selected.Add(LyricsType);
            selected.Add(SyllableLyricsType);
            selected.Add(TtmlLyricsType);
            selected.Add(UnsyncedLyricsType);
        }

        return selected;
    }

    private static string NormalizeLyricsTypeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return string.Empty;
        }

        return token.Trim().ToLowerInvariant() switch
        {
            LyricsType => LyricsType,
            "synced-lyrics" => LyricsType,
            SyllableLyricsType => SyllableLyricsType,
            "time-synced-lyrics" => SyllableLyricsType,
            "timesynced-lyrics" => SyllableLyricsType,
            "time_synced_lyrics" => SyllableLyricsType,
            "syllablelyrics" => SyllableLyricsType,
            TtmlLyricsType => TtmlLyricsType,
            "ttml" => TtmlLyricsType,
            "ttmllyrics" => TtmlLyricsType,
            "ttml_lyrics" => TtmlLyricsType,
            UnsyncedLyricsType => UnsyncedLyricsType,
            "unsyncedlyrics" => UnsyncedLyricsType,
            "unsynced" => UnsyncedLyricsType,
            "unsynchronized-lyrics" => UnsyncedLyricsType,
            "unsynchronised-lyrics" => UnsyncedLyricsType,
            _ => string.Empty
        };
    }
}
