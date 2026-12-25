using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Web.Services.AutoTag;

namespace DeezSpoTag.Web.Services;

public sealed class ShazamRecognitionService : IDisposable
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RuntimeProbeSuccessCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RuntimeProbeFailureRetryTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RuntimeBootstrapCooldown = TimeSpan.FromMinutes(3);
    // Keep file recognition in the same validated 12–14 second band as live capture.
    // Both attempts are compared; a first result is never sufficient to override a known identity.
    private static readonly int[] AudioOnlySignatureRetryWindowsSeconds = [12, 14];
    private static readonly TimeSpan RecognizerStartupTimeout = TimeSpan.FromSeconds(30);
    private const int RecognizerFingerprintTimeoutSeconds = 30;
    private static readonly TimeSpan RecognizerProcessTimeout = TimeSpan.FromSeconds(75);
    // Network retries share this budget. Startup and fingerprinting have independent
    // deadlines; the overall ceiling also bounds stage transitions and shutdown.
    private const int RecognizerScriptTimeoutSeconds = 12;
    private const int RecognizerScriptMaxRetries = 3;
    // Shazam throttles per source IP (about five requests a minute observed
    // upstream), so a 429 is a host-wide condition shared by every recognition,
    // live or batch. One cooldown keeps a single answer from becoming a burst.
    private static readonly TimeSpan RateLimitCooldown = TimeSpan.FromMinutes(1);
    private const string ToolsDirectory = "Tools";
    private const string ShazamPortDirectory = "shazam_port";
    private static readonly string[] BashExecutableCandidates =
    {
        "/usr/bin/bash",
        "/bin/bash"
    };
    private const int ProbeProcessTimeoutMs = 10000;
    private const int BootstrapTimeoutMs = 300000;
    // Must cover every symbol recognize.py imports at startup (the aiohttp_retry and
    // shazamio import block inside recognize_async). A runtime that passes this check
    // but lacks one of them fails the recognizer during its startup stage, so the
    // dependency bootstrap never gets the chance to repair it.
    private const string RuntimeImportCheckArgs =
        "-c \"import shazamio; import shazamio_core; from aiohttp_retry import ExponentialRetry; from shazamio import HTTPClient, RateLimited, SearchParams, Shazam\"";
    private static readonly Regex TrackIdRegex = new(@"/track/(?<id>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static string ReplaceWithTimeout(string input, string pattern, string replacement, RegexOptions options = RegexOptions.None)
        => Regex.Replace(input, pattern, replacement, options, RegexTimeout);
    private readonly IWebHostEnvironment _environment;
    private readonly ShazamDiscoveryService _discoveryService;
    private readonly ILogger<ShazamRecognitionService> _logger;
    private readonly SemaphoreSlim _recognizerGate = new(1, 1);
    private readonly object _rateLimitSync = new();
    private DateTimeOffset _rateLimitedUntilUtc = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<int, Process> _activeRecognizerProcesses = new();
    private readonly SemaphoreSlim _runtimeProbeGate = new(1, 1);
    private volatile RecognizerRuntimeProbe? _runtimeProbe;
    private volatile bool _runtimeProbeRetryPending;
    private DateTimeOffset _runtimeProbeCheckedAtUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBootstrapAttemptUtc = DateTimeOffset.MinValue;
    private string? _lastProbeErrorLogged;
    private bool _hasLoggedProbeRecovery;

    public ShazamRecognitionService(
        IWebHostEnvironment environment,
        ShazamDiscoveryService discoveryService,
        ILogger<ShazamRecognitionService> logger)
    {
        _environment = environment;
        _discoveryService = discoveryService;
        _logger = logger;
    }

    public Task<ShazamTrackCard?> GetSongDetailsAsync(ShazamRecognitionInfo recognized, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(recognized.TrackId)) return Task.FromResult<ShazamTrackCard?>(null);
        var card = new ShazamTrackCard(recognized.TrackId, recognized.Title ?? "", recognized.Artist ?? "",
            recognized.Album, recognized.Genre, recognized.Label, recognized.ReleaseDate, recognized.ArtworkUrl,
            recognized.Url, recognized.AppleMusicUrl, recognized.SpotifyUrl, recognized.Isrc,
            recognized.DurationMs is > 0 and <= int.MaxValue ? (int)recognized.DurationMs.Value : null,
            recognized.Key, recognized.Language, recognized.Composer, recognized.Lyricist, recognized.Publisher,
            recognized.TrackNumber, recognized.DiscNumber, recognized.Explicit, recognized.AlbumAdamId,
            recognized.ArtistIds, recognized.ArtistAdamIds, recognized.Tags);
        return _discoveryService.GetSongDetailsAsync(card, token);
    }

    // An unprobed runtime reads as available on purpose. Probing spawns processes and can
    // trigger a dependency bootstrap, so a user request must never be what pays for it; a
    // genuinely broken runtime still surfaces a precise error from the recognizer run.
    private static readonly RecognizerRuntimeProbe UnknownProbe = new(true, null);

    public bool IsAvailable => (_runtimeProbe ?? UnknownProbe).IsAvailable;

    public string? AvailabilityError => (_runtimeProbe ?? UnknownProbe).Error;

    /// <summary>
    /// True when the cached probe is missing or past its time to live. Driven by the
    /// background probe worker, never by a request.
    /// </summary>
    public bool IsRuntimeProbeStale(DateTimeOffset nowUtc)
    {
        var probe = _runtimeProbe;
        if (probe == null)
        {
            return true;
        }

        var ttl = probe.IsAvailable && !_runtimeProbeRetryPending
            ? RuntimeProbeSuccessCacheTtl
            : RuntimeProbeFailureRetryTtl;
        return nowUtc - _runtimeProbeCheckedAtUtc >= ttl;
    }

    /// <summary>
    /// Re-probes the recognizer runtime, bootstrapping dependencies if the script allows it.
    /// Intended to be called only from the background probe worker.
    /// </summary>
    public async Task RefreshRuntimeProbeAsync(CancellationToken cancellationToken)
    {
        // Skip rather than queue: a probe already running produces the same answer.
        if (!await _runtimeProbeGate.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var refreshed = await ProbeRecognizerRuntimeAsync(now, cancellationToken);
            RecordRuntimeProbeResult(refreshed.IsAvailable, refreshed.TimedOut, refreshed.Error, now);
        }
        finally
        {
            _runtimeProbeGate.Release();
        }
    }

    private void RecordRuntimeProbeResult(bool available, bool timedOut, string? error, DateTimeOffset checkedAt)
    {
        var previous = _runtimeProbe;
        _runtimeProbeRetryPending = timedOut;
        _runtimeProbeCheckedAtUtc = checkedAt;
        if (timedOut && previous is { IsAvailable: true })
        {
            _logger.LogWarning("Shazam runtime check timed out; retaining last successful availability and retrying shortly. {Reason}", error);
            return;
        }
        var current = new RecognizerRuntimeProbe(available, error, timedOut);
        _runtimeProbe = current;
        LogRuntimeProbeTransition(previous, current);
    }

    private void LogRuntimeProbeTransition(RecognizerRuntimeProbe? previous, RecognizerRuntimeProbe current)
    {
        if (!current.IsAvailable)
        {
            if (!string.Equals(_lastProbeErrorLogged, current.Error, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Shazam recognizer unavailable: {Reason}",
                    string.IsNullOrWhiteSpace(current.Error) ? "unknown reason" : current.Error);
                _lastProbeErrorLogged = current.Error;
            }
            _hasLoggedProbeRecovery = false;
            return;
        }

        if (!_hasLoggedProbeRecovery && previous is { IsAvailable: false })
        {
            _logger.LogInformation("Shazam recognizer runtime recovered and is now available.");
        }

        _hasLoggedProbeRecovery = true;
        _lastProbeErrorLogged = null;
    }

    public ShazamRecognitionInfo? Recognize(string filePath, CancellationToken cancellationToken = default)
    {
        var attempt = RecognizeWithResilience(filePath, cancellationToken);
        return attempt.Matched ? attempt.Recognition : null;
    }

    public async Task<ShazamRecognitionInfo?> RecognizeAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var attempt = await RecognizeAttemptAsync(filePath, cancellationToken);
        return attempt.Matched ? attempt.Recognition : null;
    }

    public Task<ShazamRecognitionAttempt> RecognizeAttemptAsync(
        string filePath,
        CancellationToken cancellationToken = default)
        => RecognizeWithResilienceAsync(filePath, cancellationToken);

    private async Task<ShazamRecognitionAttempt> RecognizeWithResilienceAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var invalidInputAttempt = BuildInvalidInputAttempt(filePath);
        if (invalidInputAttempt != null)
        {
            return invalidInputAttempt;
        }

        ShazamRecognitionAttempt? firstRecognizerFailure = null;
        var audioOnlyMatches = new List<ShazamRecognitionAttempt>();
        foreach (var signatureWindowSeconds in AudioOnlySignatureRetryWindowsSeconds)
        {
            var attempt = await RecognizeAudioOnlyWithDetailsAsync(
                filePath,
                signatureWindowSeconds,
                cancellationToken);
            if (attempt.Outcome == ShazamRecognitionOutcome.RateLimited)
            {
                // Stop spending windows on the throttle, but keep what already matched.
                if (audioOnlyMatches.Count == 0)
                {
                    return attempt;
                }

                break;
            }

            var earlyResult = RecordAudioOnlyAttempt(attempt, audioOnlyMatches, ref firstRecognizerFailure);
            if (earlyResult is not null)
            {
                return earlyResult;
            }
        }

        return FinishAudioOnlySelection(audioOnlyMatches, firstRecognizerFailure);
    }

    /// <summary>
    /// Single-window audio-only recognition for the interactive live-capture path.
    /// Async throughout so a request thread is never parked waiting on the recognizer
    /// subprocess while holding the shared recognizer slot.
    /// </summary>
    public async Task<ShazamRecognitionAttempt> RecognizeAudioOnlyAsync(
        string filePath,
        int signatureWindowSeconds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var invalidInputAttempt = BuildInvalidInputAttempt(filePath);
        if (invalidInputAttempt != null)
        {
            return invalidInputAttempt;
        }

        return await RecognizeAudioOnlyWithDetailsAsync(filePath, signatureWindowSeconds, cancellationToken);
    }

    private async Task<ShazamRecognitionAttempt> RecognizeAudioOnlyWithDetailsAsync(
        string filePath,
        int signatureWindowSeconds,
        CancellationToken cancellationToken)
    {
        var portedExecution = await RunPortedRecognizerAsync(
            filePath,
            signatureWindowSeconds,
            cancellationToken);
        if (portedExecution.State == PortedRecognizerState.Recognized
            && portedExecution.Recognition != null)
        {
            var fromPorted = BuildFallbackPortedInfo(portedExecution.Recognition)
                ?? await TryResolveDetailedPortedInfoAsync(portedExecution.Recognition, cancellationToken);
            if (fromPorted?.HasCoreMetadata == true)
            {
                return new ShazamRecognitionAttempt
                {
                    Outcome = ShazamRecognitionOutcome.Matched,
                    Recognition = fromPorted
                };
            }
        }

        var failure = portedExecution.State switch
        {
            PortedRecognizerState.Unavailable => new PortedFailureState(true, false, portedExecution.Error),
            PortedRecognizerState.RateLimited => new PortedFailureState(false, false, portedExecution.Error, RateLimited: true),
            PortedRecognizerState.Error => new PortedFailureState(false, true, portedExecution.Error),
            _ => PortedFailureState.None
        };
        return BuildFailureAttempt(failure);
    }

    public ShazamRecognitionAttempt RecognizeForSource(string filePath,
        Func<ShazamRecognitionInfo, bool> acceptsIdentity, CancellationToken cancellationToken)
        => RecognizeWithResilience(filePath, cancellationToken, acceptsIdentity);

    private ShazamRecognitionAttempt RecognizeWithResilience(string filePath, CancellationToken cancellationToken,
        Func<ShazamRecognitionInfo, bool>? acceptsIdentity = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var invalidInputAttempt = BuildInvalidInputAttempt(filePath);
        if (invalidInputAttempt != null)
        {
            return invalidInputAttempt;
        }

        ShazamRecognitionAttempt? firstRecognizerFailure = null;
        ShazamRecognitionAttempt? rateLimitedAttempt = null;
        var audioOnlyMatches = new List<ShazamRecognitionAttempt>();
        foreach (var attempt in AudioOnlySignatureRetryWindowsSeconds.Select(signatureWindowSeconds => RecognizeWithDetails(
                     filePath,
                     signatureWindowSeconds: signatureWindowSeconds,
                     cancellationToken: cancellationToken)))
        {
            if (attempt.Outcome == ShazamRecognitionOutcome.RateLimited)
            {
                // Stop spending windows on the throttle, but keep what already matched;
                // the identity filtering below still runs on those matches.
                if (audioOnlyMatches.Count == 0)
                {
                    return attempt;
                }

                rateLimitedAttempt = attempt;
                break;
            }

            var earlyResult = RecordAudioOnlyAttempt(attempt, audioOnlyMatches, ref firstRecognizerFailure);
            if (earlyResult is not null)
            {
                return earlyResult;
            }
        }

        if (acceptsIdentity is not null && audioOnlyMatches.Count > 0)
        {
            var compatible = audioOnlyMatches.Where(attempt => acceptsIdentity(attempt.Recognition!)).ToList();
            if (compatible.Count > 0)
                return FinishAudioOnlySelection(compatible, firstRecognizerFailure);
            if (rateLimitedAttempt is not null)
                return rateLimitedAttempt;
            var corroborated = audioOnlyMatches.Count > 1
                && audioOnlyMatches.Select(attempt => BuildFingerprintIdentity(attempt.Recognition!))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                && audioOnlyMatches.Select(attempt => attempt.Recognition!.Isrc?.Trim())
                    .Where(isrc => !string.IsNullOrWhiteSpace(isrc))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1;
            return new ShazamRecognitionAttempt
            {
                Outcome = ShazamRecognitionOutcome.NoMatch,
                Error = corroborated
                    ? "Repeated Shazam recognition of the same recording conflicts with the source identity."
                    : "Shazam candidates disagree; continuing without adopting their identity.",
                HasIdentityConflict = corroborated,
                Recognition = corroborated ? audioOnlyMatches[0].Recognition : null
            };
        }
        return FinishAudioOnlySelection(audioOnlyMatches, firstRecognizerFailure);
    }

    private static ShazamRecognitionAttempt? RecordAudioOnlyAttempt(
        ShazamRecognitionAttempt attempt,
        List<ShazamRecognitionAttempt> matches,
        ref ShazamRecognitionAttempt? firstRecognizerFailure)
    {
        if (attempt.Matched)
        {
            matches.Add(attempt);
            return null;
        }
        if (attempt.Outcome == ShazamRecognitionOutcome.RecognizerUnavailable)
        {
            return attempt;
        }
        if (attempt.Outcome == ShazamRecognitionOutcome.RecognizerError && firstRecognizerFailure == null)
        {
            firstRecognizerFailure = attempt;
        }
        return null;
    }

    private static ShazamRecognitionAttempt FinishAudioOnlySelection(
        IReadOnlyList<ShazamRecognitionAttempt> matches,
        ShazamRecognitionAttempt? firstRecognizerFailure)
    {
        var selected = SelectBestAudioOnlyAttempt(matches);
        if (selected is not null)
        {
            return selected;
        }
        if (matches.Count > 0)
        {
            return new ShazamRecognitionAttempt
            {
                Outcome = ShazamRecognitionOutcome.NoMatch,
                Error = "Conflicting Shazam fingerprint results."
            };
        }
        return firstRecognizerFailure ?? new ShazamRecognitionAttempt
        {
            Outcome = ShazamRecognitionOutcome.NoMatch
        };
    }

    private static ShazamRecognitionAttempt? SelectBestAudioOnlyAttempt(IReadOnlyList<ShazamRecognitionAttempt> attempts)
    {
        var matches = attempts
            .Where(attempt => attempt.Matched && attempt.Recognition != null)
            .Select(attempt => new FingerprintCandidate(attempt, BuildFingerprintIdentity(attempt.Recognition!)))
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Identity))
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }

        var groups = matches
            .GroupBy(candidate => candidate.Identity, StringComparer.OrdinalIgnoreCase)
            .Select(group => new FingerprintCandidateGroup(
                group.Key,
                group.Count(),
                group.Select(candidate => candidate.Attempt).OrderByDescending(ScoreFingerprintAttempt).First()))
            .OrderByDescending(group => group.Count)
            .ThenByDescending(group => ScoreFingerprintAttempt(group.BestAttempt))
            .ToList();
        if (groups.Count == 1)
        {
            AddFingerprintSelectionAudit(groups[0].BestAttempt, groups[0].Count, matches.Count, false);
            return groups[0].BestAttempt;
        }

        var best = groups[0];
        var next = groups[1];
        if (best.Count > next.Count || HasShazamIsrc(best.BestAttempt) != HasShazamIsrc(next.BestAttempt))
        {
            AddFingerprintSelectionAudit(best.BestAttempt, best.Count, matches.Count, true);
            return best.BestAttempt;
        }

        return null;
    }

    private static string BuildFingerprintIdentity(ShazamRecognitionInfo recognition)
    {
        var trackId = FirstNonEmpty(recognition.TrackId, ParseTrackId(recognition.Url));
        if (!string.IsNullOrWhiteSpace(trackId))
        {
            return $"id:{trackId}";
        }

        var artist = FirstNonEmpty(recognition.Artist, recognition.Artists.FirstOrDefault());
        var title = AutoTagSimilarity.NormalizeText(recognition.Title ?? string.Empty);
        var normalizedArtist = AutoTagSimilarity.NormalizeText(artist ?? string.Empty);
        return string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(normalizedArtist)
            ? string.Empty
            : $"text:{title}|{normalizedArtist}";
    }

    private static int ScoreFingerprintAttempt(ShazamRecognitionAttempt attempt)
    {
        var recognition = attempt.Recognition;
        if (recognition == null)
        {
            return 0;
        }

        var score = 0;
        if (!string.IsNullOrWhiteSpace(recognition.Isrc))
        {
            score += 20;
        }

        if (!string.IsNullOrWhiteSpace(recognition.TrackId))
        {
            score += 10;
        }

        if (!string.IsNullOrWhiteSpace(recognition.Url))
        {
            score += 5;
        }

        if (recognition.Artists.Any(value => !string.IsNullOrWhiteSpace(value)))
        {
            score += 3;
        }

        if (!string.IsNullOrWhiteSpace(recognition.Album))
        {
            score += 2;
        }

        return score;
    }

    private static bool HasShazamIsrc(ShazamRecognitionAttempt attempt)
        => !string.IsNullOrWhiteSpace(attempt.Recognition?.Isrc);

    private static void AddFingerprintSelectionAudit(
        ShazamRecognitionAttempt attempt,
        int selectedIdentityCount,
        int totalMatchCount,
        bool hadConflict)
    {
        var recognition = attempt.Recognition;
        if (recognition == null)
        {
            return;
        }

        recognition.Tags["SHAZAM_FINGERPRINT_SELECTED_COUNT"] = new List<string> { selectedIdentityCount.ToString(CultureInfo.InvariantCulture) };
        recognition.Tags["SHAZAM_FINGERPRINT_TOTAL_MATCHES"] = new List<string> { totalMatchCount.ToString(CultureInfo.InvariantCulture) };
        recognition.Tags["SHAZAM_FINGERPRINT_HAD_CONFLICT"] = new List<string> { hadConflict ? "true" : "false" };
    }

    public ShazamRecognitionAttempt RecognizeWithDetails(
        string filePath,
        int? signatureWindowSeconds = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var invalidInputAttempt = BuildInvalidInputAttempt(filePath);
        if (invalidInputAttempt != null)
        {
            return invalidInputAttempt;
        }

        // Fingerprint only. The former RecognitionMode.SearchAssisted branch fingerprinted
        // first and then scored text-search candidates; no caller ever requested it, so the
        // whole candidate pipeline was unreachable.
        var portedStatus = EvaluatePortedRecognizer(filePath, signatureWindowSeconds, out var matchedFromPorted, cancellationToken);
        if (matchedFromPorted != null)
        {
            return matchedFromPorted;
        }

        return BuildFailureAttempt(portedStatus);
    }

    private static ShazamRecognitionAttempt? BuildInvalidInputAttempt(string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
        {
            return null;
        }

        return new ShazamRecognitionAttempt
        {
            Outcome = ShazamRecognitionOutcome.InvalidInput,
            Error = "Audio file is missing or unreadable."
        };
    }

    private PortedFailureState EvaluatePortedRecognizer(
        string filePath,
        int? signatureWindowSeconds,
        out ShazamRecognitionAttempt? matchedAttempt,
        CancellationToken cancellationToken)
    {
        matchedAttempt = null;
        var portedExecution = RunPortedRecognizer(filePath, signatureWindowSeconds, cancellationToken);
        if (portedExecution.State == PortedRecognizerState.Recognized && portedExecution.Recognition != null)
        {
            var fromPorted = ResolveFromPorted(portedExecution.Recognition, cancellationToken);
            if (fromPorted?.HasCoreMetadata == true)
            {
                matchedAttempt = new ShazamRecognitionAttempt
                {
                    Outcome = ShazamRecognitionOutcome.Matched,
                    Recognition = fromPorted
                };
            }

            return PortedFailureState.None;
        }

        if (portedExecution.State == PortedRecognizerState.Unavailable)
        {
            return new PortedFailureState(true, false, portedExecution.Error);
        }

        if (portedExecution.State == PortedRecognizerState.RateLimited)
        {
            return new PortedFailureState(false, false, portedExecution.Error, RateLimited: true);
        }

        if (portedExecution.State == PortedRecognizerState.Error)
        {
            return new PortedFailureState(false, true, portedExecution.Error);
        }

        return PortedFailureState.None;
    }

    private static ShazamRecognitionAttempt BuildFailureAttempt(PortedFailureState state)
        => BuildFailureAttempt(state.RecognizerUnavailable, state.RecognizerFailed, state.RecognizerError, state.RateLimited);

    private static ShazamRecognitionAttempt BuildFailureAttempt(bool recognizerUnavailable, bool recognizerFailed, string? recognizerError, bool rateLimited = false)
    {
        if (recognizerUnavailable)
        {
            return new ShazamRecognitionAttempt
            {
                Outcome = ShazamRecognitionOutcome.RecognizerUnavailable,
                Error = FirstNonEmpty(recognizerError, "Shazam recognizer script is unavailable.")
            };
        }

        if (rateLimited)
        {
            return new ShazamRecognitionAttempt
            {
                Outcome = ShazamRecognitionOutcome.RateLimited,
                Error = FirstNonEmpty(recognizerError, "Shazam rate limited the request.")
            };
        }

        if (recognizerFailed)
        {
            return new ShazamRecognitionAttempt
            {
                Outcome = ShazamRecognitionOutcome.RecognizerError,
                Error = FirstNonEmpty(recognizerError, "Shazam recognizer execution failed.")
            };
        }

        return new ShazamRecognitionAttempt
        {
            Outcome = ShazamRecognitionOutcome.NoMatch
        };
    }

    private readonly record struct PortedFailureState(bool RecognizerUnavailable, bool RecognizerFailed, string? RecognizerError, bool RateLimited = false)
    {
        public static PortedFailureState None => new(false, false, null);
    }

    private string GetRecognizerScriptPath()
    {
        return Path.Join(_environment.ContentRootPath, ToolsDirectory, ShazamPortDirectory, "recognize.py");
    }

    private string ResolvePythonExecutable()
    {
        var explicitPython = Environment.GetEnvironmentVariable("SHAZAM_PYTHON");
        if (!string.IsNullOrWhiteSpace(explicitPython) && File.Exists(explicitPython))
        {
            return explicitPython;
        }

        var shazamRuntimeRoot = Path.Join(_environment.ContentRootPath, ToolsDirectory, ShazamPortDirectory, ".venv");
        var runtimeCandidate = EnumeratePythonCandidates(shazamRuntimeRoot)
            .FirstOrDefault(File.Exists);
        if (!string.IsNullOrWhiteSpace(runtimeCandidate))
        {
            return runtimeCandidate;
        }

        var vibePython = Environment.GetEnvironmentVariable("VIBE_ANALYZER_PYTHON");
        if (!string.IsNullOrWhiteSpace(vibePython) && File.Exists(vibePython))
        {
            return vibePython;
        }

        var localVenvRoot = Path.Join(_environment.ContentRootPath, ToolsDirectory, "venv");
        var localCandidate = EnumeratePythonCandidates(localVenvRoot)
            .FirstOrDefault(File.Exists);
        if (!string.IsNullOrWhiteSpace(localCandidate))
        {
            return localCandidate;
        }

        return "python3";
    }

    private static IEnumerable<string> EnumeratePythonCandidates(string venvRoot)
    {
        yield return Path.Join(venvRoot, "bin", "python3");
        yield return Path.Join(venvRoot, "bin", "python");
        yield return Path.Join(venvRoot, "Scripts", "python.exe");
    }

    private PortedRecognizerExecution RunPortedRecognizer(
        string filePath,
        int? signatureWindowSeconds,
        CancellationToken cancellationToken)
        => RunPortedRecognizerAsync(filePath, signatureWindowSeconds, cancellationToken).GetAwaiter().GetResult();

    private async Task<PortedRecognizerExecution> RunPortedRecognizerAsync(
        string filePath,
        int? signatureWindowSeconds,
        CancellationToken cancellationToken)
    {
        if (TryBuildRateLimitedExecution() is { } rateLimited)
        {
            return rateLimited;
        }

        var scriptPath = GetRecognizerScriptPath();

        // Only a probe that positively failed short-circuits. An absent probe means the
        // background worker has not run yet, and blocking a capture on it would reintroduce
        // exactly the request-path stall this avoids.
        if (_runtimeProbe is { IsAvailable: false } runtimeProbe)
        {
            return new PortedRecognizerExecution
            {
                State = PortedRecognizerState.Unavailable,
                Error = runtimeProbe.Error
            };
        }

        var pythonExecutable = ResolvePythonExecutable();
        var startInfo = CreateRecognizerProcessStartInfo(scriptPath, filePath, pythonExecutable, signatureWindowSeconds);
        string? decodeTempPath = null;
        await _recognizerGate.WaitAsync(cancellationToken);
        try
        {
            // The gate queue can outlive the check above: a call that waited while
            // another recognition tripped the limit must not spawn and extend it.
            if (TryBuildRateLimitedExecution() is { } queuedRateLimited)
            {
                return queuedRateLimited;
            }

            using var process = new Process { StartInfo = startInfo };
            if (!TryStartRecognizerProcess(process, pythonExecutable, out var startError))
            {
                return new PortedRecognizerExecution
                {
                    State = PortedRecognizerState.Error,
                    Error = startError
                };
            }

            _activeRecognizerProcesses[process.Id] = process;
            try
            {
                using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                overall.CancelAfter(RecognizerProcessTimeout);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                timeout.CancelAfter(RecognizerStartupTimeout);
                var stageIndex = 0;
                var stageClock = Stopwatch.StartNew();
                string[] stages = ["startup", "fingerprint", "request", "complete"];
                // Fingerprint and request budgets carry +1s of headroom over the
                // script's own internal deadlines so the script's richer per-stage
                // failure is reported before the host's watchdog cleans up.
                TimeSpan[] budgets = [RecognizerStartupTimeout,
                    TimeSpan.FromSeconds(RecognizerFingerprintTimeoutSeconds + 1),
                    TimeSpan.FromSeconds(RecognizerScriptTimeoutSeconds + 1), TimeSpan.FromSeconds(2)];
                async Task<string> ReadDiagnosticsAsync()
                {
                    var errors = new System.Text.StringBuilder();
                    while (await process.StandardError.ReadLineAsync() is { } line)
                    {
                        if (errors.Length < 8192) errors.AppendLine(line);
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                            // Track the recognizer's temporary decode target so the
                            // host can delete it after a hard process-tree kill that
                            // removes the script before its own cleanup could run.
                            if (doc.RootElement.TryGetProperty("decodeTempPath", out var decodeTemp)
                                && decodeTemp.ValueKind == JsonValueKind.String)
                            {
                                decodeTempPath = decodeTemp.GetString();
                            }

                            if (!doc.RootElement.TryGetProperty("shazamStage", out var phase)
                                || phase.ValueKind != JsonValueKind.String) continue;
                            var next = Array.IndexOf(stages, phase.GetString());
                            if (next <= Volatile.Read(ref stageIndex)) continue;
                            Volatile.Write(ref stageIndex, next);
                            timeout.CancelAfter(budgets[next]);
                            _logger.LogInformation("Shazam recognition entered {Stage} after {ElapsedMs}ms in previous stage. {Diagnostic}", stages[next], stageClock.ElapsedMilliseconds, line);
                            stageClock.Restart();
                        }
                        catch (JsonException) { /* Dependency stderr is not necessarily JSON. */ }
                    }
                    return errors.ToString();
                }
                string? rateLimitedOutputLine = null;
                async Task<string> ReadOutputAsync()
                {
                    var output = new System.Text.StringBuilder();
                    while (await process.StandardOutput.ReadLineAsync() is { } line)
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object
                                && doc.RootElement.TryGetProperty("rateLimited", out var limited)
                                && limited.ValueKind == JsonValueKind.True)
                                Volatile.Write(ref rateLimitedOutputLine, line);
                        }
                        catch (JsonException) { /* Non-protocol stdout is not evidence of a throttle. */ }
                        if (output.Length < 1024 * 1024) output.AppendLine(line);
                    }
                    return output.ToString();
                }
                var stdoutTask = ReadOutputAsync();
                var stderrTask = ReadDiagnosticsAsync();
                // Pipe owners other than the direct child may survive termination; if
                // either drain faults after cancellation, observe it without blocking.
                _ = Task.WhenAll(stdoutTask, stderrTask).ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    var terminated = TryTerminateRecognizerProcess(process);
                    // A descendant may still hold a redirected pipe open. Never wait
                    // indefinitely for its drain after terminating the parent.
                    if (terminated)
                    {
                        try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1)); }
                        catch (TimeoutException)
                        {
                            _logger.LogDebug("Shazam recognizer output pipes remained open after process termination.");
                        }
                    }
                    var outputAtTimeout = Volatile.Read(ref rateLimitedOutputLine);
                    if (!string.IsNullOrWhiteSpace(outputAtTimeout))
                    {
                        var reported = ParsePortedRecognizerOutput(outputAtTimeout);
                        if (reported.State == PortedRecognizerState.RateLimited) return reported;
                    }
                    var stageIndexAtTimeout = Volatile.Read(ref stageIndex);
                    var stage = stages[stageIndexAtTimeout];
                    _logger.LogWarning("Shazam recognition timed out during {Stage} (stage budget {Seconds}s).", stage, budgets[stageIndexAtTimeout].TotalSeconds);
                    return new PortedRecognizerExecution
                    {
                        State = PortedRecognizerState.Error,
                        Error = terminated
                            ? $"Shazam recognizer timed out during {stage} (stage budget {budgets[stageIndexAtTimeout].TotalSeconds:0}s)."
                            : $"Shazam recognizer timed out during {stage} and its process did not terminate."
                    };
                }
                catch (OperationCanceledException)
                {
                    TryTerminateRecognizerProcess(process);
                    // A cancelled run still must not leak the decode temp file:
                    // wait bounded for the stderr drain that carries its path
                    // before the finally below performs the cleanup.
                    try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1)); }
                    catch (TimeoutException) { /* Leftover cleanup reads whatever arrived. */ }
                    throw;
                }

                // A child that exits can leave descendants holding redirected pipes.
                // Keep the normal result bounded just like the timeout cleanup.
                try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException)
                {
                    var partial = Volatile.Read(ref rateLimitedOutputLine);
                    if (!string.IsNullOrWhiteSpace(partial))
                    {
                        var reported = ParsePortedRecognizerOutput(partial);
                        if (reported.State == PortedRecognizerState.RateLimited) return reported;
                    }
                    return new PortedRecognizerExecution
                    {
                        State = PortedRecognizerState.Error,
                        Error = "Shazam recognizer output did not finish after process exit."
                    };
                }
                var stdout = stdoutTask.Result.Trim();
                var stderr = stderrTask.Result.Trim();
                if (process.ExitCode != 0)
                {
                    var rateLimitAtExit = Volatile.Read(ref rateLimitedOutputLine);
                    if (!string.IsNullOrWhiteSpace(rateLimitAtExit))
                    {
                        var limited = ParsePortedRecognizerOutput(rateLimitAtExit);
                        if (limited.State == PortedRecognizerState.RateLimited) return limited;
                    }
                    if (!string.IsNullOrWhiteSpace(stdout))
                    {
                        var reported = ParsePortedRecognizerOutput(stdout);
                        if (reported.State is PortedRecognizerState.Error or PortedRecognizerState.RateLimited) return reported;
                    }
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Shazam ported recognizer exited with code {Code}. stderr={Stderr}", process.ExitCode, stderr);
                    }
                    return new PortedRecognizerExecution
                    {
                        State = PortedRecognizerState.Error,
                        Error = BuildRecognizerExitError(process.ExitCode, stderr)
                    };
                }

                if (string.IsNullOrWhiteSpace(stdout))
                {
                    _logger.LogDebug("Shazam ported recognizer returned empty output.");
                    return new PortedRecognizerExecution
                    {
                        State = PortedRecognizerState.Error,
                        Error = "Shazam recognizer returned empty output."
                    };
                }

                return ParsePortedRecognizerOutput(stdout);
            }
            finally
            {
                _activeRecognizerProcesses.TryRemove(process.Id, out _);
                if (!process.HasExited)
                {
                    TryTerminateRecognizerProcess(process);
                }
            }
        }
        finally
        {
            // The script deletes its own temporary decode file on success, failure
            // and cancellation; this covers a process-tree kill that removes the
            // script before its cleanup could run.
            CleanupLeftoverDecodeTemp(decodeTempPath);
            _recognizerGate.Release();
        }
    }

    private void CleanupLeftoverDecodeTemp(string? decodeTempPath)
    {
        if (string.IsNullOrWhiteSpace(decodeTempPath) || !File.Exists(decodeTempPath))
        {
            return;
        }

        // The recognizer's decode targets always carry this mkstemp prefix
        // inside the shared temp directory; reject anything else third-party
        // stderr output could ever inject before touching the file system.
        var expectedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var actualRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Path.GetDirectoryName(decodeTempPath) ?? string.Empty));
        var prefixOk = Path.GetFileName(decodeTempPath).StartsWith("shazam-decode-", StringComparison.Ordinal);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootOk = string.Equals(expectedRoot, actualRoot, comparison)
            || actualRoot.StartsWith(expectedRoot + Path.DirectorySeparatorChar, comparison);
        if (!prefixOk || !rootOk)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Ignoring unrecognized Shazam decode temp path {Path}.", decodeTempPath);
            }
            return;
        }

        try
        {
            File.Delete(decodeTempPath);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Deleted Shazam recognizer temporary decode file {Path}.", decodeTempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Could not delete Shazam recognizer temporary decode file {Path}.", decodeTempPath);
            }
        }
    }

    private PortedRecognizerExecution? TryBuildRateLimitedExecution()
    {
        if (!TryGetRateLimitCooldown(out var remaining))
        {
            return null;
        }

        _logger.LogDebug("Shazam recognition skipped: host cooldown, {Seconds:0}s remaining.", remaining.TotalSeconds);
        return new PortedRecognizerExecution
        {
            State = PortedRecognizerState.RateLimited,
            Error = $"Shazam rate limited this host; cooling down for {Math.Ceiling(remaining.TotalSeconds):0}s."
        };
    }

    private bool TryGetRateLimitCooldown(out TimeSpan remaining)
    {
        lock (_rateLimitSync)
        {
            remaining = _rateLimitedUntilUtc - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero;
        }
    }

    private void BeginRateLimitCooldown()
    {
        lock (_rateLimitSync)
        {
            _rateLimitedUntilUtc = DateTimeOffset.UtcNow + RateLimitCooldown;
        }
    }

    private static bool TryTerminateRecognizerProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(5000) && !process.HasExited)
                {
                    return false;
                }
            }
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return process.HasExited;
        }
    }

    public int ActiveRecognizerProcessCount => _activeRecognizerProcesses.Count;

    public void Dispose()
    {
        foreach (var process in _activeRecognizerProcesses.Values)
        {
            TryTerminateRecognizerProcess(process);
        }
        _activeRecognizerProcesses.Clear();
        _recognizerGate.Dispose();
        _runtimeProbeGate.Dispose();
    }

    private ProcessStartInfo CreateRecognizerProcessStartInfo(
        string scriptPath,
        string filePath,
        string pythonExecutable,
        int? signatureWindowSeconds)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = pythonExecutable,
            WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? _environment.ContentRootPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add(filePath);
        if (signatureWindowSeconds.HasValue)
        {
            startInfo.ArgumentList.Add("--signature-seconds");
            startInfo.ArgumentList.Add(Math.Clamp(signatureWindowSeconds.Value, 3, 20).ToString());
        }

        // Give the script explicit fingerprint and request deadlines so it can
        // report the failed stage before the host's cleanup deadline kills it.
        startInfo.ArgumentList.Add("--timeout");
        startInfo.ArgumentList.Add(RecognizerScriptTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--fingerprint-timeout");
        startInfo.ArgumentList.Add(RecognizerFingerprintTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--max-retries");
        startInfo.ArgumentList.Add(RecognizerScriptMaxRetries.ToString(CultureInfo.InvariantCulture));
        // E-AC-3/Atmos audio needs an FFmpeg decode before fingerprinting; reuse
        // the host's existing FFmpeg configuration instead of making the script
        // guess. The script keeps its direct path when no tool is resolvable.
        var ffmpegPath = FfmpegPathResolver.ResolveExecutable();
        if (!string.IsNullOrWhiteSpace(ffmpegPath))
        {
            startInfo.ArgumentList.Add("--ffmpeg");
            startInfo.ArgumentList.Add(ffmpegPath);
        }

        var ffprobePath = FfmpegPathResolver.ResolveFfprobeExecutable();
        if (!string.IsNullOrWhiteSpace(ffprobePath))
        {
            startInfo.ArgumentList.Add("--ffprobe");
            startInfo.ArgumentList.Add(ffprobePath);
        }

        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        return startInfo;
    }

    private bool TryStartRecognizerProcess(Process process, string pythonExecutable, out string? error)
    {
        try
        {
            process.Start();
            error = null;
            return true;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to start Shazam ported recognizer using {Python}.", pythonExecutable);
            }
            error = $"Failed to start Shazam recognizer with '{pythonExecutable}'. {ex.Message}";
            return false;
        }
    }

    private async Task<RecognizerRuntimeProbe> ProbeRecognizerRuntimeAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var scriptPath = GetRecognizerScriptPath();
        if (!File.Exists(scriptPath))
        {
            return new RecognizerRuntimeProbe(false, $"Shazam recognizer script not found at '{scriptPath}'.");
        }

        var probe = await TryProbeRecognizerRuntimeAsync(cancellationToken);
        if (probe.IsAvailable || probe.TimedOut)
        {
            return probe;
        }

        if (!ShouldAttemptRuntimeBootstrap(nowUtc))
        {
            return probe;
        }

        var bootstrapError = await TryBootstrapShazamRuntimeAsync(cancellationToken);
        if (bootstrapError != null)
        {
            return new RecognizerRuntimeProbe(
                false,
                FirstNonEmpty(
                    probe.Error,
                    bootstrapError,
                    "Modern Shazam runtime dependencies are unavailable."));
        }

        var postBootstrapProbe = await TryProbeRecognizerRuntimeAsync(cancellationToken);
        if (postBootstrapProbe.IsAvailable || postBootstrapProbe.TimedOut)
        {
            return postBootstrapProbe;
        }

        return new RecognizerRuntimeProbe(
            false,
            FirstNonEmpty(
                postBootstrapProbe.Error,
                probe.Error,
                "Modern Shazam runtime dependencies are unavailable."));
    }

    private async Task<RecognizerRuntimeProbe> TryProbeRecognizerRuntimeAsync(CancellationToken cancellationToken)
    {
        var pythonExecutable = ResolvePythonExecutable();
        var pythonProbe = await RunProbeProcessAsync(pythonExecutable, "--version", cancellationToken: cancellationToken);
        if (!pythonProbe.IsAvailable)
        {
            return pythonProbe;
        }

        var runtimeImportCheckArgs = RuntimeImportCheckArgs;
        var runtimeImportProbe = await RunProbeProcessAsync(
            pythonExecutable,
            runtimeImportCheckArgs,
            useShellArgumentParsing: true,
            cancellationToken: cancellationToken);
        if (!runtimeImportProbe.IsAvailable)
        {
            return runtimeImportProbe;
        }

        return new RecognizerRuntimeProbe(true, null);
    }

    private bool ShouldAttemptRuntimeBootstrap(DateTimeOffset nowUtc)
    {
        if (nowUtc - _lastBootstrapAttemptUtc < RuntimeBootstrapCooldown)
        {
            return false;
        }

        var setupScriptPath = GetRuntimeSetupScriptPath();
        return File.Exists(setupScriptPath);
    }

    /// <summary>
    /// Runs the dependency bootstrap. Returns null on success, otherwise the failure reason.
    /// </summary>
    private async Task<string?> TryBootstrapShazamRuntimeAsync(CancellationToken cancellationToken)
    {
        _lastBootstrapAttemptUtc = DateTimeOffset.UtcNow;
        var setupScriptPath = GetRuntimeSetupScriptPath();
        if (!File.Exists(setupScriptPath))
        {
            return $"Shazam runtime bootstrap script not found at '{setupScriptPath}'.";
        }

        if (OperatingSystem.IsWindows())
        {
            return "Automatic Shazam runtime bootstrap is only supported on Unix-like hosts.";
        }

        var bootstrapPython = ResolveBootstrapPythonExecutable();
        var bashExecutable = ResolveBashExecutable();
        if (string.IsNullOrWhiteSpace(bashExecutable))
        {
            return "Unable to locate bash executable in expected system paths.";
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = bashExecutable,
            WorkingDirectory = Path.GetDirectoryName(setupScriptPath) ?? _environment.ContentRootPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(setupScriptPath);
        startInfo.Environment["PYTHONUNBUFFERED"] = "1";
        if (!string.IsNullOrWhiteSpace(bootstrapPython))
        {
            startInfo.Environment["SHAZAM_BOOTSTRAP_PYTHON"] = bootstrapPython;
        }

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.Start();

            // pip writes far more than a pipe buffer holds. Draining both streams before
            // waiting is what stops the child from blocking on a full pipe and never exiting.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(BootstrapTimeoutMs);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryTerminateRecognizerProcess(process);
                return "Timed out while bootstrapping Shazam runtime dependencies.";
            }
            catch (OperationCanceledException)
            {
                TryTerminateRecognizerProcess(process);
                throw;
            }

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();
            if (process.ExitCode != 0)
            {
                return FirstNonEmpty(
                    stderr,
                    stdout,
                    $"Shazam runtime bootstrap exited with code {process.ExitCode}.");
            }

            _logger.LogInformation("Shazam runtime bootstrap completed successfully.");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed to execute Shazam runtime bootstrap script.");
            }

            return $"Failed to execute Shazam runtime bootstrap script. {ex.Message}";
        }
    }

    private string GetRuntimeSetupScriptPath()
    {
        return Path.Join(_environment.ContentRootPath, ToolsDirectory, ShazamPortDirectory, "setup_runtime.sh");
    }

    private static string? ResolveBashExecutable()
    {
        return BashExecutableCandidates
            .FirstOrDefault(File.Exists);
    }

    private string ResolveBootstrapPythonExecutable()
    {
        var explicitBootstrap = Environment.GetEnvironmentVariable("SHAZAM_BOOTSTRAP_PYTHON");
        if (!string.IsNullOrWhiteSpace(explicitBootstrap))
        {
            return explicitBootstrap.Trim();
        }

        var runtimePython = ResolvePythonExecutable();
        if (!string.IsNullOrWhiteSpace(runtimePython))
        {
            return runtimePython;
        }

        return "python3";
    }

    /// <summary>
    /// Runs a probe command, distinguishing a missed deadline from an explicit failure.
    /// </summary>
    private async Task<RecognizerRuntimeProbe> RunProbeProcessAsync(
        string fileName,
        string arguments,
        bool useShellArgumentParsing = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (useShellArgumentParsing)
            {
                process.StartInfo.Arguments = arguments;
            }
            else
            {
                process.StartInfo.ArgumentList.Add(arguments);
            }

            process.Start();

            // Drain before waiting so a chatty probe cannot deadlock on a full pipe.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeProcessTimeoutMs);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryTerminateRecognizerProcess(process);
                return new RecognizerRuntimeProbe(false, $"Command '{fileName} {arguments}' timed out.", TimedOut: true);
            }
            catch (OperationCanceledException)
            {
                TryTerminateRecognizerProcess(process);
                throw;
            }

            await stdoutTask;
            var stderr = (await stderrTask).Trim();
            if (process.ExitCode == 0)
            {
                return new RecognizerRuntimeProbe(true, null);
            }

            return new RecognizerRuntimeProbe(false, string.IsNullOrWhiteSpace(stderr)
                ? $"Command '{fileName} {arguments}' exited with code {process.ExitCode}."
                : stderr);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Failed probing Shazam recognizer dependency {FileName} {Arguments}.", fileName, arguments);
            }
            return new RecognizerRuntimeProbe(false, ex.Message);
        }
    }

    private static string BuildRecognizerExitError(int exitCode, string stderr)
    {
        var detail = string.IsNullOrWhiteSpace(stderr) ? null : stderr;
        return detail == null
            ? $"Shazam recognizer exited with code {exitCode}."
            : $"Shazam recognizer exited with code {exitCode}. {detail}";
    }

    private PortedRecognizerExecution ParsePortedRecognizerOutput(string stdout)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;

            if (!IsOkResponse(root))
            {
                return BuildNonOkExecution(root);
            }

            if (root.TryGetProperty("matched", out var matchedElement)
                && matchedElement.ValueKind == JsonValueKind.False)
            {
                return BuildNoMatchExecution();
            }

            var result = ParseRecognitionResult(root);
            if (!HasRecognizedPayload(result))
            {
                return BuildNoMatchExecution();
            }

            return new PortedRecognizerExecution
            {
                State = PortedRecognizerState.Recognized,
                Recognition = result
            };
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Failed to parse Shazam ported recognizer output.");
            return new PortedRecognizerExecution
            {
                State = PortedRecognizerState.Error,
                Error = $"Failed to parse Shazam recognizer output. {ex.Message}"
            };
        }
    }

    private static bool IsOkResponse(JsonElement root)
    {
        return root.TryGetProperty("ok", out var okElement)
            && okElement.ValueKind == JsonValueKind.True;
    }

    private PortedRecognizerExecution BuildNonOkExecution(JsonElement root)
    {
        var error = root.TryGetProperty("error", out var errElement) && errElement.ValueKind == JsonValueKind.String
            ? errElement.GetString()
            : null;
        var rateLimited = root.TryGetProperty("rateLimited", out var rateLimitedElement)
            && rateLimitedElement.ValueKind == JsonValueKind.True;
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Shazam ported recognizer did not return ok=true. rateLimited={RateLimited} error={Error}", rateLimited, error ?? "unknown");
        }

        if (rateLimited)
        {
            BeginRateLimitCooldown();
            return new PortedRecognizerExecution
            {
                State = PortedRecognizerState.RateLimited,
                Error = FirstNonEmpty(error, "Shazam rate limited the request.")
            };
        }

        return new PortedRecognizerExecution
        {
            State = PortedRecognizerState.Error,
            Error = FirstNonEmpty(error, "Shazam recognizer returned a non-ok response.")
        };
    }

    private static PortedRecognizerExecution BuildNoMatchExecution()
    {
        return new PortedRecognizerExecution
        {
            State = PortedRecognizerState.NoMatch
        };
    }

    private static bool HasRecognizedPayload(PortedRecognitionResult result)
    {
        return !string.IsNullOrWhiteSpace(result.TrackId)
            || !string.IsNullOrWhiteSpace(result.Title)
            || !string.IsNullOrWhiteSpace(result.Artist);
    }

    private static PortedRecognitionResult ParseRecognitionResult(JsonElement root)
    {
        var result = new PortedRecognitionResult();
        PopulateFromSummary(root, result);
        PopulateFromResponseTrack(root, result);
        return result;
    }

    private static void PopulateFromSummary(JsonElement root, PortedRecognitionResult result)
    {
        if (!root.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        result.TrackId = ReadString(summary, "trackId");
        result.Title = ReadString(summary, "title");
        result.Artist = ReadString(summary, AutoTagLiterals.ArtistTag);
        result.Isrc = ReadString(summary, "isrc");
        result.Url = ReadString(summary, "url");
        result.AppleMusicUrl = ReadString(summary, "appleMusicUrl");
    }

    private static void PopulateFromResponseTrack(JsonElement root, PortedRecognitionResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.TrackId) && !string.IsNullOrWhiteSpace(result.Title))
        {
            return;
        }

        if (!root.TryGetProperty("response", out var response)
            || response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("track", out var track)
            || track.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        result.TrackId ??= FirstNonEmpty(
            ReadString(track, "key"),
            ReadString(track, "id"),
            ReadString(track, "track_id"),
            ReadString(track, "trackId"));
        result.Title ??= FirstNonEmpty(ReadString(track, "title"), ReadString(track, "name"));
        result.Artist ??= FirstNonEmpty(ReadString(track, "subtitle"), ReadString(track, AutoTagLiterals.ArtistTag));
        result.Isrc ??= ReadString(track, "isrc");
        result.Url ??= FirstNonEmpty(ReadString(track, "url"), ReadNestedString(track, "share", "href"));
    }

    private static string? ReadString(JsonElement source, string propertyName)
    {
        if (!source.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string? ReadNestedString(JsonElement source, string objectProperty, string propertyName)
    {
        if (!source.TryGetProperty(objectProperty, out var nested) || nested.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ReadString(nested, propertyName);
    }

    private ShazamRecognitionInfo? ResolveFromPorted(PortedRecognitionResult ported, CancellationToken cancellationToken)
    {
        // Prefer recognizer output directly to keep recognition latency aligned with upstream flow.
        var fallbackInfo = BuildFallbackPortedInfo(ported);
        if (fallbackInfo != null)
        {
            return fallbackInfo;
        }

        return TryResolveDetailedPortedInfo(ported, cancellationToken);
    }

    private ShazamRecognitionInfo? TryResolveDetailedPortedInfo(PortedRecognitionResult ported, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ported.TrackId))
        {
            return null;
        }

        try
        {
            var card = _discoveryService.GetTrackAsync(ported.TrackId, cancellationToken).GetAwaiter().GetResult();
            if (card == null)
            {
                return null;
            }

            var info = BuildInfo(card);
            if (string.IsNullOrWhiteSpace(info.Isrc))
            {
                info.Isrc = ported.Isrc;
            }

            if (string.IsNullOrWhiteSpace(info.Url))
            {
                info.Url = ported.Url;
            }

            return info.HasCoreMetadata ? info : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(
                ex,
                "Shazam track enrichment lookup failed for trackId {TrackId}. Falling back to recognizer metadata.",
                ported.TrackId);
            return null;
        }
    }

    private async Task<ShazamRecognitionInfo?> TryResolveDetailedPortedInfoAsync(
        PortedRecognitionResult ported,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ported.TrackId))
        {
            return null;
        }

        try
        {
            var card = await _discoveryService.GetTrackAsync(ported.TrackId, cancellationToken);
            if (card == null)
            {
                return null;
            }

            var info = BuildInfo(card);
            info.Isrc = FirstNonEmpty(info.Isrc, ported.Isrc);
            info.Url = FirstNonEmpty(info.Url, ported.Url);
            return info.HasCoreMetadata ? info : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(
                ex,
                "Shazam track enrichment lookup failed for trackId {TrackId}. Falling back to recognizer metadata.",
                ported.TrackId);
            return null;
        }
    }

    private static ShazamRecognitionInfo? BuildFallbackPortedInfo(PortedRecognitionResult ported)
    {
        var title = FirstNonEmpty(ported.Title);
        var artist = FirstNonEmpty(ported.Artist);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var infoFallback = new ShazamRecognitionInfo
        {
            Title = title,
            Artist = artist,
            Artists = SplitArtists(artist),
            Isrc = FirstNonEmpty(ported.Isrc),
            TrackId = FirstNonEmpty(ported.TrackId),
            Url = FirstNonEmpty(ported.Url),
            AppleMusicUrl = FirstNonEmpty(ported.AppleMusicUrl)
        };

        if (infoFallback.Artists.Count == 0)
        {
            infoFallback.Artists.Add(artist);
        }

        if (!string.IsNullOrWhiteSpace(infoFallback.TrackId))
        {
            infoFallback.Tags["SHAZAM_TRACK_ID"] = new List<string> { infoFallback.TrackId! };
        }

        if (!string.IsNullOrWhiteSpace(infoFallback.Url))
        {
            infoFallback.Tags["SHAZAM_URL"] = new List<string> { infoFallback.Url! };
        }

        if (!string.IsNullOrWhiteSpace(infoFallback.Isrc))
        {
            infoFallback.Tags["SHAZAM_ISRC"] = new List<string> { infoFallback.Isrc! };
        }

        return infoFallback;
    }

    private static ShazamRecognitionInfo BuildInfo(ShazamTrackCard card)
    {
        var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (card.Tags != null)
        {
            foreach (var (tagKey, values) in card.Tags)
            {
                if (string.IsNullOrWhiteSpace(tagKey))
                {
                    continue;
                }

                var normalizedValues = values?
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Select(value => value.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                    ?? new List<string>();
                if (normalizedValues.Count == 0)
                {
                    continue;
                }

                tags[tagKey.Trim()] = normalizedValues;
            }
        }

        var artists = SplitArtists(card.Artist);
        var tagArtist = GetTag(tags, "SHAZAM_ARTIST", "ARTIST");
        if (!string.IsNullOrWhiteSpace(tagArtist))
        {
            artists = artists
                .Concat(SplitArtists(tagArtist))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var url = FirstNonEmpty(
            card.Url,
            GetTag(tags, "SHAZAM_URL", "URL", "SHAZAM_TRACK_URL"));
        var trackId = FirstNonEmpty(
            string.IsNullOrWhiteSpace(card.Id) ? null : card.Id,
            ParseTrackId(url),
            GetTag(tags, "SHAZAM_TRACK_ID", "SHAZAM_TRACKID", "SHAZAM_TRACK_KEY"));
        var title = FirstNonEmpty(card.Title, GetTag(tags, "TITLE", "SHAZAM_TITLE"));
        var album = FirstNonEmpty(card.Album, GetTag(tags, "SHAZAM_ALBUM", "ALBUM"));
        var genre = FirstNonEmpty(card.Genre, GetTag(tags, "SHAZAM_GENRE", "GENRE"));
        var label = FirstNonEmpty(card.Label, GetTag(tags, "SHAZAM_LABEL", "LABEL"));
        var releaseDate = FirstNonEmpty(card.ReleaseDate, GetTag(tags, "SHAZAM_RELEASE_DATE", "DATE", "YEAR"));
        var isrc = FirstNonEmpty(card.Isrc, GetTag(tags, "ISRC", "SHAZAM_ISRC"));
        var artworkUrl = FirstNonEmpty(
            card.ArtworkUrl,
            GetTag(tags, "SHAZAM_ARTWORK", "SHAZAM_ART_URL", "ARTWORK", "COVERART"));
        var artworkHqUrl = FirstNonEmpty(
            GetTag(tags, "SHAZAM_ARTWORK_HQ", "SHAZAM_ART_HQ_URL", "COVERARTHQ"),
            artworkUrl);
        var key = FirstNonEmpty(card.Key, GetTag(tags, "SHAZAM_MUSICAL_KEY", "SHAZAM_META_KEY"), GetTag(tags, "SHAZAM_KEY"));
        var durationMs = card.DurationMs ?? ParseDurationMs(GetTag(tags, "SHAZAM_DURATION_MS", "SHAZAM_META_DURATION", "SHAZAM_META_TIME", "SHAZAM_META_LENGTH"));
        var artistIds = card.ArtistIds?.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            ?? GetTagValues(tags, "SHAZAM_ARTIST_IDS");
        var artistAdamIds = card.ArtistAdamIds?.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            ?? GetTagValues(tags, "SHAZAM_ARTIST_ADAM_IDS");
        var trackNumber = card.TrackNumber ?? ParseInt(GetTag(tags, "SHAZAM_TRACK_NUMBER", "SHAZAM_META_TRACK_NUMBER", "SHAZAM_META_TRACK"));
        var discNumber = card.DiscNumber ?? ParseInt(GetTag(tags, "SHAZAM_DISC_NUMBER", "SHAZAM_META_DISC_NUMBER", "SHAZAM_META_DISC"));
        var explicitValue = card.Explicit ?? ParseBool(GetTag(tags, "SHAZAM_EXPLICIT", "SHAZAM_META_EXPLICIT", "SHAZAM_META_CONTENT_RATING"));
        var language = FirstNonEmpty(card.Language, GetTag(tags, "SHAZAM_LANGUAGE", "LANGUAGE", "SHAZAM_META_LANGUAGE"));
        var composer = FirstNonEmpty(card.Composer, GetTag(tags, "SHAZAM_COMPOSER", "COMPOSER", "SHAZAM_META_COMPOSER", "SHAZAM_META_COMPOSED_BY", "SHAZAM_META_MUSIC_BY"));
        var lyricist = FirstNonEmpty(card.Lyricist, GetTag(tags, "SHAZAM_LYRICIST", "LYRICIST", "SHAZAM_META_LYRICIST"));
        var publisher = FirstNonEmpty(card.Publisher, GetTag(tags, "SHAZAM_PUBLISHER", "PUBLISHER", "SHAZAM_META_PUBLISHER"));
        var albumAdamId = FirstNonEmpty(card.AlbumAdamId, GetTag(tags, "SHAZAM_ALBUM_ADAM_ID"));
        var appleMusicUrl = FirstNonEmpty(card.AppleMusicUrl, GetTag(tags, "SHAZAM_APPLE_MUSIC_URL"));
        var spotifyUrl = FirstNonEmpty(card.SpotifyUrl, GetTag(tags, "SHAZAM_SPOTIFY_URL"));
        var youtubeUrl = FirstNonEmpty(GetTag(tags, "SHAZAM_YOUTUBE_URL"));

        return new ShazamRecognitionInfo
        {
            Title = title,
            Artist = artists.FirstOrDefault() ?? card.Artist,
            Artists = artists,
            Isrc = isrc,
            DurationMs = durationMs,
            TrackId = trackId,
            Url = url,
            Genre = genre,
            Album = album,
            Label = label,
            ReleaseDate = releaseDate,
            ArtworkUrl = artworkUrl,
            ArtworkHqUrl = artworkHqUrl,
            Key = key,
            AlbumAdamId = albumAdamId,
            ArtistIds = artistIds,
            ArtistAdamIds = artistAdamIds,
            TrackNumber = trackNumber,
            DiscNumber = discNumber,
            Explicit = explicitValue,
            Language = language,
            Composer = composer,
            Lyricist = lyricist,
            Publisher = publisher,
            AppleMusicUrl = appleMusicUrl,
            SpotifyUrl = spotifyUrl,
            YoutubeUrl = youtubeUrl,
            SongDetails = card.SongDetails,
            Tags = tags
        };
    }

    private static List<string> SplitArtists(string? artists)
    {
        if (string.IsNullOrWhiteSpace(artists))
        {
            return new List<string>();
        }

        return artists
            .Split([",", "&", ";", " feat. ", " ft. ", " featuring "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? GetTag(Dictionary<string, List<string>> tags, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!tags.TryGetValue(key, out var values) || values == null)
            {
                continue;
            }

            var value = values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static List<string> GetTagValues(Dictionary<string, List<string>> tags, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!tags.TryGetValue(key, out var values) || values == null || values.Count == 0)
            {
                continue;
            }

            var normalized = values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (normalized.Count > 0)
            {
                return normalized;
            }
        }

        return new List<string>();
    }

    private static int? ParseInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : null;
    }

    private static long? ParseDurationMs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Contains(':'))
        {
            var parts = trimmed.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                return null;
            }

            long totalSeconds = 0;
            foreach (var part in parts)
            {
                if (!long.TryParse(part, out var value) || value < 0)
                {
                    return null;
                }

                totalSeconds = checked((totalSeconds * 60) + value);
            }

            return totalSeconds > 0 ? totalSeconds * 1000 : null;
        }

        if (!long.TryParse(trimmed, out var numeric) || numeric <= 0)
        {
            return null;
        }

        return numeric <= 1000 ? numeric * 1000 : numeric;
    }

    private static bool? ParseBool(string? raw) => ShazamSharedParsing.ParseExplicitFlag(raw);

    private static string? ParseTrackId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var match = TrackIdRegex.Match(url);
        if (!match.Success)
        {
            return null;
        }

        return match.Groups["id"].Value.Trim();
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .FirstOrDefault();
    }

    private sealed class PortedRecognitionResult
    {
        public string? AppleMusicUrl { get; set; }
        public string? TrackId { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Isrc { get; set; }
        public string? Url { get; set; }
    }

    private sealed class PortedRecognizerExecution
    {
        public PortedRecognizerState State { get; init; }
        public PortedRecognitionResult? Recognition { get; init; }
        public string? Error { get; init; }
    }

    private enum PortedRecognizerState
    {
        Recognized,
        NoMatch,
        RateLimited,
        Error,
        Unavailable
    }

    private sealed record FingerprintCandidate(ShazamRecognitionAttempt Attempt, string Identity);
    private sealed record FingerprintCandidateGroup(string Identity, int Count, ShazamRecognitionAttempt BestAttempt);
    private sealed record RecognizerRuntimeProbe(bool IsAvailable, string? Error, bool TimedOut = false);
}

public sealed class ShazamRecognitionAttempt
{
    public ShazamRecognitionOutcome Outcome { get; init; }
    public ShazamRecognitionInfo? Recognition { get; init; }
    public string? Error { get; init; }
    public bool HasIdentityConflict { get; init; }

    public bool Matched =>
        Outcome == ShazamRecognitionOutcome.Matched &&
        Recognition != null;
}

public enum ShazamRecognitionOutcome
{
    Matched,
    NoMatch,
    RecognizerError,
    RecognizerUnavailable,
    InvalidInput,
    RateLimited
}

public sealed class ShazamRecognitionInfo
{
    public DeezSpoTag.Web.Services.AutoTag.AutoTagTrack? SongDetails { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public List<string> Artists { get; set; } = new();
    public string? Isrc { get; set; }
    public long? DurationMs { get; set; }
    public string? TrackId { get; set; }
    public string? Url { get; set; }
    public string? Genre { get; set; }
    public string? Album { get; set; }
    public string? Label { get; set; }
    public string? ReleaseDate { get; set; }
    public string? ArtworkUrl { get; set; }
    public string? ArtworkHqUrl { get; set; }
    public string? Key { get; set; }
    public string? AlbumAdamId { get; set; }
    public List<string> ArtistIds { get; set; } = new();
    public List<string> ArtistAdamIds { get; set; } = new();
    public int? TrackNumber { get; set; }
    public int? DiscNumber { get; set; }
    public bool? Explicit { get; set; }
    public string? Language { get; set; }
    public string? Composer { get; set; }
    public string? Lyricist { get; set; }
    public string? Publisher { get; set; }
    public string? AppleMusicUrl { get; set; }
    public string? SpotifyUrl { get; set; }
    public string? YoutubeUrl { get; set; }
    public Dictionary<string, List<string>> Tags { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasCoreMetadata =>
        !string.IsNullOrWhiteSpace(Title) &&
        (!string.IsNullOrWhiteSpace(Artist) || Artists.Any(value => !string.IsNullOrWhiteSpace(value)));
}
