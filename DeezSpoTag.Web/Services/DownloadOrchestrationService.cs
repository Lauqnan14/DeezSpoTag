using DeezSpoTag.Services.Download.Soulseek;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Web.Services.Notifications;
using DeezSpoTag.Web.Services.AutoTag;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Plex;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Services;

public sealed class DownloadOrchestrationService : BackgroundService, IDownloadQueueExecutionGate
{
    private sealed record AutoTagStages(bool HasEnrichment, bool HasEnhancement);
    private sealed record EnhancementTarget(
        string FolderId,
        string RootPath,
        string? FolderProfileReference,
        TimeSpan? ScheduleInterval,
        bool IsDue,
        DateTimeOffset? LastRunAtUtc);
    private sealed record AutomationProfileContext(
        List<TaggingProfile> Profiles,
        AutoTagDefaultsDto Defaults,
        TaggingProfile? DefaultProfile,
        IReadOnlyDictionary<long, FolderDto> FoldersById);
    private sealed record PipelineRunContext(
        DateTimeOffset PipelineStartedAt,
        string DownloadRootPath,
        IReadOnlyList<PipelineWorkGroup> Groups);
    private sealed record PipelineWorkGroup(
        long DestinationFolderId,
        TaggingProfile AutomationProfile,
        string AutomationConfigJson,
        AutoTagStages Stages,
        IReadOnlyList<DownloadQueueItem> PendingItems,
        IReadOnlyList<string> PendingQueueUuids,
        IReadOnlyList<string> SourceFilePaths,
        IReadOnlyDictionary<string, DateTimeOffset> PendingCompletionMarkers,
        /// <summary>
        ///     Which enrichment operation owns this group. Soulseek audio waits for its own operation, which
        ///     resolves identity from the file rather than from the tags a catalogue download arrived with.
        /// </summary>
        string RunIntent = AutoTagLiterals.RunIntentDownloadEnrichment);
    private sealed record PipelineEnrichmentResult(string Status, bool SafeToContinue, bool SafeToPersist);
    private sealed record EnhancementTargetPlan(List<EnhancementTarget> Targets, List<EnhancementTarget> DueTargets);
    private sealed record EnhancementTargetRunResult(bool Attempted, bool PausedForEnrichment);
    private sealed record EnhancementPauseRequest(
        string? FallbackJobId,
        EnhancementPauseReason Reason,
        string ConfigLogMessage);
    public enum OrchestrationPhase
    {
        Idle,
        Downloading,
        RetrySweep,
        EnrichmentCountdown,
        Enriching,
        EnhancementRunning,
        EnhancementResumeCooldown
    }
    public sealed record OrchestrationStatusSnapshot(
        OrchestrationPhase Phase,
        DateTimeOffset PhaseEnteredUtc,
        DateTimeOffset? QueueIdleSinceUtc,
        DateTimeOffset? CountdownUntilUtc,
        DateTimeOffset? LastEnrichmentFinishedUtc,
        DateTimeOffset? EnhancementResumeNotBeforeUtc,
        bool PipelineRequested,
        bool RetrySweepPending,
        bool EnhancementInterruptedByEnrichment,
        int ActiveDownloadCount,
        bool TaggingInProgress);

    private enum EnhancementPauseReason
    {
        PendingPipeline
    }

    private static bool IsInterruptibleEnhancementTrigger(string? trigger)
    {
        return string.Equals(trigger, AutoTagLiterals.ManualTrigger, StringComparison.OrdinalIgnoreCase)
               || string.Equals(trigger, AutoTagLiterals.ScheduleTrigger, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAutomationInterruptibleEnhancementTrigger(string? trigger)
    {
        return string.Equals(trigger, AutoTagLiterals.ScheduleTrigger, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldPauseEnhancementJobForEnrichment(AutoTagJob? job, EnhancementPauseReason reason)
    {
        if (job == null
            || !string.Equals(job.Status, AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(job.RunIntent, AutoTagLiterals.RunIntentEnhancementOnly, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(job.RunIntent, AutoTagLiterals.RunIntentEnhancementRecentDownloads, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (reason == EnhancementPauseReason.PendingPipeline
            && IsAutomationInterruptibleEnhancementTrigger(job.Trigger))
        {
            return true;
        }

        return IsInterruptibleEnhancementTrigger(job.Trigger);
    }
    private sealed record EnhancementExecutionResult(List<EnhancementTarget> AttemptedTargets, bool PausedForEnrichment);
    private sealed class EnhancementScheduleState
    {
        public Dictionary<string, DateTimeOffset> LastRunByFolderId { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> LastScheduleByFolderId { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RecentDownloadEnhancementState
    {
        public Dictionary<string, string> LastCheckedLocalDateByProfileId { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ProcessedQueueUuids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class ProcessedCompletionState
    {
        public Dictionary<string, DateTimeOffset> ProcessedByQueueItem { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class OrchestrationRuntimeState
    {
        public bool EnhancementResumeAwaitingPipelineCompletion { get; set; }
        public bool EnhancementInterruptedByEnrichment { get; set; }
        public DateTimeOffset? LastEnrichmentFinishedUtc { get; set; }
        public DateTimeOffset? EnhancementResumeNotBeforeUtc { get; set; }
        public List<string> PendingEnhancementResumeFolderIds { get; set; } = new();

        /// <summary>Legacy field: root paths are no longer persisted (one canonical representation).
        /// Kept for load-time migration of pre-existing state files; always written empty.</summary>
        public List<string> PendingEnhancementResumeRootPaths { get; set; } = new();
    }

    private static readonly Regex ScheduleTokenRegex = new(
        @"^\s*(\d+)\s*([dhwm])\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(250));
    private static readonly HashSet<string> StagingAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac",
        ".wav",
        ".aiff",
        ".aif",
        ".alac",
        ".m4a",
        ".m4b",
        ".mp4",
        ".aac",
        ".mp3",
        ".wma",
        ".ogg",
        ".opus",
        ".oga",
        ".ape",
        ".wv",
        ".mp2",
        ".mp1",
        ".tta",
        ".dsf",
        ".dff",
        ".mka"
    };
    private static readonly TimeSpan StagingGateLogThrottle = TimeSpan.FromMinutes(1);
    private const string WarningLogLevel = "warning";
    private const string ErrorLogLevel = "error";
    private const string EnrichmentStatusRunning = "running";
    private const string EnrichmentStatusCompleted = "completed";
    private const string EnrichmentStatusFailed = "failed";
    private const string EnrichmentStatusCanceled = "canceled";
    private const string EnrichmentStatusInterrupted = "interrupted";
    private const string EnrichmentStatusNotRequired = "not_required";
    private const string QueueStatusQueued = "queued";
    private const string QueueStatusInQueue = "inqueue";
    private const string QueueStatusRetrying = "retrying";
    private const string QueueStatusDownloading = "downloading";
    private const string QueueStatusComplete = "complete";
    private const string QueueStatusCancelled = "cancelled";
    private static readonly TimeSpan EnhancementResumeDelay = TimeSpan.FromMinutes(30);
    private const int StagingCloseBlockedThreshold = 3;
    private const string FinalizationStatusBlocked = "blocked";
    private const string FolderContentVideo = "video";
    private const string FolderContentPodcast = "podcast";
    private const string FolderContentAtmos = "atmos";
    private const string FolderContentOther = "other";
    private static readonly JsonSerializerOptions ScheduleJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly DeezSpoTag.Services.Download.Shared.Models.INotificationSink _notifications;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly DownloadQueueRecoveryService _queueRecoveryService;
    private readonly DownloadCancellationRegistry _cancellationRegistry;
    private readonly LibraryRepository _libraryRepository;
    private readonly AutoTagService _autoTagService;
    private readonly AutoTagDownloadMoveService _downloadMoveService;
    private readonly AutoTagConfigBuilder _configBuilder;
    private readonly AutoTagProfileResolutionService _profileResolutionService;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly KnownLibraryFileIngestionService _knownFileIngestionService;
    private readonly DownloadRetryScheduler _retryScheduler;
    private readonly TrackAnalysisBackgroundService _analysisService;
    private readonly VibeAnalysisSettingsStore _vibeSettingsStore;
    private readonly WatchlistRunSignal? _watchlistRunSignal;
    private readonly LibraryConfigStore _configStore;
    private readonly BackgroundWorkCoordinator _workCoordinator;
    private readonly DownloadQueueWakeSignal _queueWakeSignal;
    private readonly IConfiguration _configuration;
    private readonly IDeezSpoTagListener _toastEvents;
    private readonly ILogger<DownloadOrchestrationService> _logger;
    private readonly string _enhancementSchedulePath;
    private readonly string _recentDownloadEnhancementStatePath;
    private readonly string _processedCompletionPath;
    private readonly string _orchestrationStatePath;
    private readonly SemaphoreSlim _pipelineLock = new(1, 1);
    private readonly SemaphoreSlim _enhancementPauseLock = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly TimeSpan _downloadIdleDelay = TimeSpan.FromSeconds(15);
    private readonly TimeSpan _orchestrationRecheckDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleRecoveryRecheckDelay = TimeSpan.FromMinutes(15);
    private readonly object _enhancementResumeLock = new();
    private readonly HashSet<string> _pendingEnhancementResumeFolderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingEnhancementResumeRootPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly IServiceProvider _serviceProvider;
    private readonly Dictionary<string, DateTimeOffset> _processedCompletionByQueueItem = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _stagingCloseAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _processedCompletionStateLock = new();
    private readonly object _phaseLock = new();
    private volatile bool _processedCompletionStateLoaded;
    private int _wakeSignalPending;

    private DateTimeOffset? _queueIdleSince;
    private readonly DownloadWorkloadWindow _workloadWindow = new();
    private string? _lastFailureSummaryId;
    private bool _pipelineRequested;
    private bool _wasQueueActive;
    private bool _taggingInProgress;
    private volatile bool _postDownloadPipelineInProgress;
    private volatile bool _enhancementStageRunning;
    private volatile bool _enhancementPauseRequested;
    private volatile bool _enhancementResumeAwaitingPipelineCompletion;
    private volatile bool _enhancementInterruptedByEnrichment;
    private string? _activeEnhancementJobId;
    private DateTimeOffset? _lastStagingGateLogAt;
    private string? _lastStagingGateLogReason;
    private DateTimeOffset? _lastEnrichmentFinishedUtc;
    private DateTimeOffset? _enhancementResumeNotBeforeUtc;
    private int _lastKnownActiveDownloadCount;
    private OrchestrationPhase _phase = OrchestrationPhase.Idle;
    private DateTimeOffset _phaseEnteredUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset? _countdownUntilUtc;

    public DownloadOrchestrationService(
        IServiceProvider serviceProvider,
        IWebHostEnvironment env,
        ILogger<DownloadOrchestrationService> logger)
    {
        _serviceProvider = serviceProvider;
        _notifications = serviceProvider.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>();
        _toastEvents = serviceProvider.GetRequiredService<IDeezSpoTagListener>();
        _queueRepository = serviceProvider.GetRequiredService<DownloadQueueRepository>();
        _queueRecoveryService = serviceProvider.GetRequiredService<DownloadQueueRecoveryService>();
        _cancellationRegistry = serviceProvider.GetRequiredService<DownloadCancellationRegistry>();
        _libraryRepository = serviceProvider.GetRequiredService<LibraryRepository>();
        _autoTagService = serviceProvider.GetRequiredService<AutoTagService>();
        _downloadMoveService = serviceProvider.GetRequiredService<AutoTagDownloadMoveService>();
        _settingsService = serviceProvider.GetRequiredService<DeezSpoTagSettingsService>();
        _configBuilder = serviceProvider.GetRequiredService<AutoTagConfigBuilder>();
        _profileResolutionService = serviceProvider.GetRequiredService<AutoTagProfileResolutionService>();
        _knownFileIngestionService = serviceProvider.GetRequiredService<KnownLibraryFileIngestionService>();
        _retryScheduler = serviceProvider.GetRequiredService<DownloadRetryScheduler>();
        _analysisService = serviceProvider.GetRequiredService<TrackAnalysisBackgroundService>();
        _vibeSettingsStore = serviceProvider.GetRequiredService<VibeAnalysisSettingsStore>();
        _watchlistRunSignal = serviceProvider.GetService<WatchlistRunSignal>();
        _configStore = serviceProvider.GetRequiredService<LibraryConfigStore>();
        _workCoordinator = serviceProvider.GetRequiredService<BackgroundWorkCoordinator>();
        _queueWakeSignal = serviceProvider.GetRequiredService<DownloadQueueWakeSignal>();
        _configuration = serviceProvider.GetRequiredService<IConfiguration>();
        _logger = logger;

        var configuredDataDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        var dataRoot = string.IsNullOrWhiteSpace(configuredDataDir)
            ? Path.Join(env.ContentRootPath, "Data")
            : configuredDataDir;
        var autoTagDataDir = Path.Join(dataRoot, "autotag");
        Directory.CreateDirectory(autoTagDataDir);
        _enhancementSchedulePath = Path.Join(autoTagDataDir, "enhancement-schedule-state.json");
        _recentDownloadEnhancementStatePath = Path.Join(autoTagDataDir, "recent-download-enhancement-state.json");
        _processedCompletionPath = Path.Join(autoTagDataDir, "processed-completions.json");
        _orchestrationStatePath = Path.Join(autoTagDataDir, "download-orchestration-state.json");
        DownloadQueueRepository.QueueStateChanged += OnQueueStateChanged;
        _autoTagService.JobCompleted += OnAutoTagJobCompleted;
        _autoTagService.JobRecovered += OnAutoTagJobRecovered;
        LoadOrchestrationRuntimeState();
    }

    private void OnAutoTagJobRecovered(AutoTagJob job)
        => QueueInterruptedEnhancementResume(job);

    public bool TaggingInProgress => _taggingInProgress || _autoTagService.HasRunningJobs();

    public OrchestrationStatusSnapshot GetStatusSnapshot()
    {
        lock (_phaseLock)
        {
            return new OrchestrationStatusSnapshot(
                _phase,
                _phaseEnteredUtc,
                _queueIdleSince,
                _countdownUntilUtc,
                _lastEnrichmentFinishedUtc,
                _enhancementResumeNotBeforeUtc,
                _pipelineRequested,
                _retryScheduler.HasPendingRetries,
                _enhancementInterruptedByEnrichment,
                _lastKnownActiveDownloadCount,
                TaggingInProgress);
        }
    }

    private void SetPhase(OrchestrationPhase nextPhase, DateTimeOffset? countdownUntilUtc = null)
    {
        lock (_phaseLock)
        {
            if (_phase != nextPhase)
            {
                _phase = nextPhase;
                _phaseEnteredUtc = DateTimeOffset.UtcNow;
            }

            _countdownUntilUtc = countdownUntilUtc;
        }
    }

    private bool IsProtectedEnrichmentPipelineRunning()
        => _postDownloadPipelineInProgress
           || _taggingInProgress
           || _autoTagService.TryGetRunningEnrichmentJobId(out _);

    public override void Dispose()
    {
        SaveOrchestrationRuntimeState();
        DownloadQueueRepository.QueueStateChanged -= OnQueueStateChanged;
        _autoTagService.JobCompleted -= OnAutoTagJobCompleted;
        _autoTagService.JobRecovered -= OnAutoTagJobRecovered;
        base.Dispose();
    }

    private void LoadOrchestrationRuntimeState()
    {
        try
        {
            if (!File.Exists(_orchestrationStatePath))
            {
                return;
            }

            var json = File.ReadAllText(_orchestrationStatePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            var state = JsonSerializer.Deserialize<OrchestrationRuntimeState>(json, ScheduleJsonOptions);
            if (state == null)
            {
                return;
            }

            _enhancementResumeAwaitingPipelineCompletion = state.EnhancementResumeAwaitingPipelineCompletion;
            _enhancementInterruptedByEnrichment = state.EnhancementInterruptedByEnrichment;
            _lastEnrichmentFinishedUtc = state.LastEnrichmentFinishedUtc;
            _enhancementResumeNotBeforeUtc = state.EnhancementResumeNotBeforeUtc;
            RestorePendingEnhancementResumeWork(
                state.PendingEnhancementResumeFolderIds,
                state.PendingEnhancementResumeRootPaths);
            if (HasPendingEnhancementResumeFolders())
            {
                _enhancementResumeAwaitingPipelineCompletion = true;
                _enhancementResumeNotBeforeUtc ??= DateTimeOffset.UtcNow.Add(EnhancementResumeDelay);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Failed to load download orchestration runtime state.");
        }
    }

    private void SaveOrchestrationRuntimeState()
    {
        try
        {
            var state = new OrchestrationRuntimeState
            {
                EnhancementResumeAwaitingPipelineCompletion = _enhancementResumeAwaitingPipelineCompletion,
                EnhancementInterruptedByEnrichment = _enhancementInterruptedByEnrichment,
                LastEnrichmentFinishedUtc = _lastEnrichmentFinishedUtc,
                EnhancementResumeNotBeforeUtc = _enhancementResumeNotBeforeUtc,
                PendingEnhancementResumeFolderIds = _pendingEnhancementResumeFolderIds.ToList()
                // PendingEnhancementResumeRootPaths is deliberately not persisted: root paths
                // live in memory only and are resolved into folder IDs at consume time. If the
                // app restarts first, JobRecovered re-queues them from the interrupted jobs.
            };

            var json = JsonSerializer.Serialize(state, ScheduleJsonOptions);
            Directory.CreateDirectory(Path.GetDirectoryName(_orchestrationStatePath)!);
            File.WriteAllText(_orchestrationStatePath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to save download orchestration runtime state.");
        }
    }

    private void RestorePendingEnhancementResumeWork(IEnumerable<string>? folderIds, IEnumerable<string>? rootPaths)
    {
        lock (_enhancementResumeLock)
        {
            if (folderIds != null)
            {
                foreach (var normalizedFolderId in folderIds
                    .Where(folderId => !string.IsNullOrWhiteSpace(folderId))
                    .Select(folderId => folderId.Trim()))
                {
                    _pendingEnhancementResumeFolderIds.Add(normalizedFolderId);
                }
            }

            if (rootPaths != null)
            {
                foreach (var normalizedRoot in rootPaths
                    .Select(rootPath => NormalizePathScope(rootPath))
                    .Where(normalizedRoot => !string.IsNullOrWhiteSpace(normalizedRoot)))
                {
                    _pendingEnhancementResumeRootPaths.Add(normalizedRoot);
                }
            }
        }
    }

    private void QueueEnhancementResumeRootPath(string rootPath, bool immediateAfterPipeline = false)
    {
        var normalizedRoot = NormalizePathScope(rootPath);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            return;
        }

        var queued = false;
        lock (_enhancementResumeLock)
        {
            queued = _pendingEnhancementResumeRootPaths.Add(normalizedRoot);
        }

        if (queued)
        {
            MarkEnhancementResumeQueued(immediateAfterPipeline);
        }
    }

    private void MarkEnhancementResumeQueued(bool immediateAfterPipeline = false)
    {
        _enhancementResumeAwaitingPipelineCompletion = true;
        _enhancementResumeNotBeforeUtc = immediateAfterPipeline
            ? DateTimeOffset.UtcNow
            : DateTimeOffset.UtcNow.Add(EnhancementResumeDelay);
        SaveOrchestrationRuntimeState();
    }

    private async Task<List<string>> ConsumeEnhancementResumeFoldersAsync(CancellationToken cancellationToken)
    {
        List<string> folderIds;
        List<string> rootPaths;
        List<string> originalFolderIds;
        lock (_enhancementResumeLock)
        {
            if (_pendingEnhancementResumeFolderIds.Count == 0
                && _pendingEnhancementResumeRootPaths.Count == 0)
            {
                return new List<string>();
            }

            folderIds = _pendingEnhancementResumeFolderIds.ToList();
            originalFolderIds = folderIds.ToList();
            rootPaths = _pendingEnhancementResumeRootPaths.ToList();
        }

        if (rootPaths.Count > 0)
        {
            var profileContext = await BuildAutomationProfileContextAsync(cancellationToken);
            folderIds.AddRange(profileContext.FoldersById.Values
                .Where(IsEnhancementEligibleFolder)
                .Where(folder => rootPaths.Any(rootPath => PathScopesOverlap(folder.RootPath, rootPath)))
                .Select(folder => folder.Id.ToString(CultureInfo.InvariantCulture)));
        }

        lock (_enhancementResumeLock)
        {
            foreach (var folderId in originalFolderIds)
            {
                _pendingEnhancementResumeFolderIds.Remove(folderId);
            }

            foreach (var rootPath in rootPaths)
            {
                _pendingEnhancementResumeRootPaths.Remove(rootPath);
            }
        }

        SaveOrchestrationRuntimeState();
        return folderIds
            .Where(folderId => !string.IsNullOrWhiteSpace(folderId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Task<DownloadQueueExecutionDecision> EvaluateDownloadGateAsync(CancellationToken cancellationToken = default)
        => EvaluateDownloadGateAsync(allowManualQueueDuringEnrichment: false, cancellationToken);

    public Task<DownloadQueueExecutionDecision> EvaluateManualQueueGateAsync(CancellationToken cancellationToken = default)
        => EvaluateDownloadGateAsync(allowManualQueueDuringEnrichment: true, cancellationToken);

    public Task<DownloadQueueExecutionDecision> EvaluateDownloadExecutionAsync(
        CancellationToken cancellationToken = default)
        => EvaluateDownloadGateAsync(cancellationToken);

    private async Task<DownloadQueueExecutionDecision> EvaluateDownloadGateAsync(
        bool allowManualQueueDuringEnrichment,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        MarkDownloadWorkloadStarted();
        if (_postDownloadPipelineInProgress)
        {
            return allowManualQueueDuringEnrichment
                ? AllowDownloads()
                : DenyDownloads("post_download_finalization", "Downloads waiting for post-enrichment finalization to finish.");
        }

        if (_autoTagService.TryGetRunningEnrichmentJobId(out _))
        {
            return allowManualQueueDuringEnrichment
                ? AllowDownloads()
                : DenyDownloads("enrichment_running", "Downloads waiting for enrichment to finish.");
        }

        var runningJobDecision = TryResolveRunningJobGateDecision(allowManualQueueDuringEnrichment);
        if (runningJobDecision != null)
        {
            return runningJobDecision;
        }

        return AllowDownloads();
    }

    /// <summary>Marks the start of a real download workload at the execution gate, so a short-lived
    /// queue cannot complete entirely between orchestration polls and miss its failure summary.</summary>
    private void MarkDownloadWorkloadStarted()
    {
        _workloadWindow.Start(DateTimeOffset.UtcNow);
    }

    private static DownloadQueueExecutionDecision AllowDownloads(bool enhancementPaused = false)
        => new(true, "open", string.Empty, enhancementPaused);

    private static DownloadQueueExecutionDecision DenyDownloads(string reasonCode, string message)
        => new(false, reasonCode, message);

    private DownloadQueueExecutionDecision? TryResolveRunningJobGateDecision(bool allowManualQueueDuringEnrichment)
    {
        if (!_autoTagService.TryGetAnyRunningJobId(out var runningJobId))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(runningJobId))
        {
            _logger.LogWarning("AutoTag reported a running job with an empty id. Allowing download.");
            return AllowDownloads();
        }

        var runningJob = _autoTagService.GetJob(runningJobId);
        if (runningJob is not null
            && string.Equals(runningJob.Status, AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase)
            && string.Equals(runningJob.RunIntent, AutoTagLiterals.RunIntentDownloadEnrichment, StringComparison.OrdinalIgnoreCase))
        {
            return allowManualQueueDuringEnrichment
                ? AllowDownloads()
                : DenyDownloads("enrichment_running", "Downloads waiting for enrichment to finish.");
        }

        return AllowDownloads();
    }

    public void MarkDownloadQueued()
    {
        if (IsProtectedEnrichmentPipelineRunning())
        {
            SignalWake();
        }
        else
        {
            _queueIdleSince = null;
            SetPhase(OrchestrationPhase.Downloading);
            SignalWake(resetIdleCountdown: true);
        }

        if (HasPendingEnhancementResumeFolders())
        {
            _enhancementResumeAwaitingPipelineCompletion = true;
        }
    }

    public void MarkRetryQueued()
    {
        if (IsProtectedEnrichmentPipelineRunning())
        {
            SignalWake();
            return;
        }

        _queueIdleSince = null;
        SetPhase(OrchestrationPhase.Downloading);
        SignalWake(resetIdleCountdown: true);
    }

    private void OnQueueStateChanged(DownloadQueueRepository.QueueStateChangedEvent stateChanged)
    {
        if (string.IsNullOrWhiteSpace(stateChanged.Status))
        {
            return;
        }

        var normalizedStatus = stateChanged.Status.Trim().ToLowerInvariant();
        if (normalizedStatus is QueueStatusQueued or QueueStatusInQueue or AutoTagLiterals.RunningStatus or QueueStatusRetrying or QueueStatusDownloading)
        {
            if (IsProtectedEnrichmentPipelineRunning())
            {
                SignalWake();
            }
            else
            {
                _queueIdleSince = null;
                SignalWake(resetIdleCountdown: true);
            }
            return;
        }

        if (normalizedStatus is AutoTagLiterals.CompletedStatus or QueueStatusComplete or AutoTagLiterals.FailedStatus or AutoTagLiterals.CanceledStatus or QueueStatusCancelled)
        {
            SignalWake();
        }
    }

    private async void OnAutoTagJobCompleted(AutoTagJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.EnhancementDownloadBatchId))
        {
            try
            {
                if (string.Equals(job.Status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase))
                {
                    var released = await _queueRepository.ReleaseEnhancementBatchAsync(
                        job.EnhancementDownloadBatchId,
                        CancellationToken.None);
                    if (released > 0 && !string.IsNullOrWhiteSpace(job.RootPath))
                    {
                        QueueEnhancementResumeRootPath(job.RootPath, immediateAfterPipeline: true);
                    }
                    _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                        DateTimeOffset.UtcNow,
                        "info",
                        $"Automation: released Enhancement download batch {job.EnhancementDownloadBatchId} ({released} item(s)); the next batch will wait for pipeline settlement."));
                }
                else
                {
                    await _queueRepository.CancelEnhancementBatchAsync(
                        job.EnhancementDownloadBatchId,
                        $"Enhancement job ended with status {job.Status}.",
                        CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to finalize Enhancement download batch {BatchId}.", job.EnhancementDownloadBatchId);
            }
        }

        QueueInterruptedEnhancementResume(job);
        SignalWake();
        _queueWakeSignal.Pulse();
    }

    private void QueueInterruptedEnhancementResume(AutoTagJob? job)
    {
        if (job == null
            // Symmetry rule: both enhancement intents are pauseable, so both must auto-resume.
            // manual_enrichment is resumed explicitly by the user (POST /jobs/{id}/resume).
            || (!string.Equals(job.RunIntent, AutoTagLiterals.RunIntentEnhancementOnly, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(job.RunIntent, AutoTagLiterals.RunIntentEnhancementRecentDownloads, StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrWhiteSpace(job.RootPath))
        {
            return;
        }

        if (!string.Equals(job.Status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(job.Status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(job.Status, AutoTagLiterals.CanceledStatus, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (IsAutomationPausedEnhancementJob(job))
        {
            return;
        }

        QueueEnhancementResumeRootPath(job.RootPath);
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: enhancement resume queued for {job.RootPath}; resume is delayed for 30 minute(s)."));
    }

    private static bool IsAutomationPausedEnhancementJob(AutoTagJob job)
        => string.Equals(job.Status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
           && job.Error?.StartsWith("Paused by automation.", StringComparison.OrdinalIgnoreCase) == true;

    private void SignalWake(bool resetIdleCountdown = false)
    {
        if (resetIdleCountdown)
        {
            _queueIdleSince = null;
        }

        if (Interlocked.Exchange(ref _wakeSignalPending, 1) == 1)
        {
            return;
        }

        try
        {
            _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            Interlocked.Exchange(ref _wakeSignalPending, 0);
        }
    }

    private async Task WaitForWakeAsync(CancellationToken cancellationToken)
    {
        var timeout = GetNextWakeDelay();

        try
        {
            await _wakeSignal.WaitAsync(timeout, cancellationToken);
        }
        finally
        {
            Interlocked.Exchange(ref _wakeSignalPending, 0);
        }
    }

    private TimeSpan GetNextWakeDelay()
    {
        DateTimeOffset? countdownUntilUtc;
        lock (_phaseLock)
        {
            countdownUntilUtc = _countdownUntilUtc;
        }

        var now = DateTimeOffset.UtcNow;
        OrchestrationPhase phase;
        lock (_phaseLock)
        {
            phase = _phase;
        }
        var deadlines = new List<DateTimeOffset>(3)
        {
            now.Add(phase == OrchestrationPhase.Idle && !_retryScheduler.HasPendingRetries
                ? IdleRecoveryRecheckDelay
                : _orchestrationRecheckDelay)
        };

        if (countdownUntilUtc.HasValue && countdownUntilUtc.Value > now)
        {
            deadlines.Add(countdownUntilUtc.Value);
        }

        if (_enhancementResumeNotBeforeUtc.HasValue && _enhancementResumeNotBeforeUtc.Value > now)
        {
            deadlines.Add(_enhancementResumeNotBeforeUtc.Value);
        }

        var nextDeadline = deadlines.Min();
        var delay = nextDeadline - now;
        return delay <= TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!BackgroundAutomationPolicy.IsEnabled(_configuration, "DownloadOrchestration"))
        {
            return;
        }

        await _workCoordinator.WaitForStartupGraceAsync(stoppingToken);
        await _queueRecoveryService.RecoverPendingPostDownloadWorkAsync(
            demoteRunningPipelineStates: true,
            stoppingToken);
        var orphanedHeldItems = await _queueRepository.CancelOrphanedEnhancementBatchesAsync(stoppingToken);
        if (orphanedHeldItems > 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: canceled {orphanedHeldItems} incomplete held Enhancement item(s) recovered after restart."));
        }
        SetPhase(OrchestrationPhase.Idle);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Download orchestration tick failed.");
            }

            try
            {
                await WaitForWakeAsync(stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    [SuppressMessage("Major Code Smell", "S3776", Justification = "Orchestration tick coordinates retries, enrichment gates, and enhancement scheduling in a single state-machine pass.")]
    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await _queueRecoveryService.RecoverPendingPostDownloadWorkAsync(cancellationToken);
        var runnableDownloadCount = await _queueRepository.GetRunnableDownloadCountAsync(cancellationToken);
        _lastKnownActiveDownloadCount = runnableDownloadCount;
        var hasRunnableDownloads = runnableDownloadCount > 0;
        var hasActiveDownloads = hasRunnableDownloads
            || await HasActiveDownloadWorkAsync(cancellationToken);
        UpdateQueueActivityState(now, hasActiveDownloads);

        await FlushDownloadFailureSummaryAsync(now, hasActiveDownloads, cancellationToken);

        var hasPendingPostDownloadEnrichment = await HasPendingPostDownloadEnrichmentAsync(cancellationToken);
        if (hasPendingPostDownloadEnrichment)
        {
            _pipelineRequested = true;
        }

        if (await TryRunRetrySweepAsync(hasRunnableDownloads, cancellationToken))
        {
            return;
        }

        if (await TryRunEnrichmentPipelineAsync(now, hasActiveDownloads, hasPendingPostDownloadEnrichment, cancellationToken))
        {
            return;
        }

        if (_enhancementStageRunning || _autoTagService.TryGetRunningEnhancementJobId(out _))
        {
            SetPhase(OrchestrationPhase.EnhancementRunning);
            return;
        }

        if (!await _pipelineLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            await RunScheduledRecentDownloadEnhancementIfDueAsync(cancellationToken);
            await RunScheduledEnhancementIfDueAsync(cancellationToken);
            if (_enhancementResumeAwaitingPipelineCompletion)
            {
                SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
            }
            else if (_enhancementStageRunning || _autoTagService.TryGetRunningEnhancementJobId(out _))
            {
                SetPhase(OrchestrationPhase.EnhancementRunning);
            }
            else if (!hasRunnableDownloads)
            {
                SetPhase(OrchestrationPhase.Idle);
            }
        }
        finally
        {
            _pipelineLock.Release();
        }
    }

    private async Task FlushDownloadFailureSummaryAsync(
        DateTimeOffset now, bool hasActiveDownloads, CancellationToken cancellationToken)
    {
        if (hasActiveDownloads || _queueIdleSince is null) return;
        if (_workloadWindow.Capture() is not { } captured) return;
        var (since, generation) = captured;

        // Any concurrent start increments the generation; the final compare rejects a stale flush
        // even if all persisted checks already reported idle.
        if (await _retryScheduler.HasPendingRetriesAsync(cancellationToken)) return;
        if (await _queueRepository.HasActiveDownloadsAsync(cancellationToken)) return;
        if (_cancellationRegistry.HasActiveProcessors) return;
        var until = DateTimeOffset.UtcNow;
        if (!_workloadWindow.TryClose(since, generation)) return;

        var workloadId = since.UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var failures = await _queueRepository.GetFinalFailuresSinceAsync(since, until, cancellationToken);
        var summary = DownloadFailureSummaryBuilder.Build(workloadId, failures);
        if (summary is null || summary.Id == _lastFailureSummaryId) return;
        _lastFailureSummaryId = summary.Id;
        try
        {
            _toastEvents.Send("summaryToast", GroupedToastSummaryBuilder.ToSignalR(summary));
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogDebug(ex, "Failed publishing download failure summary toast.");
        }

        try
        {
            var lines = summary.Items
                .OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"• {item.Label} — {item.Detail}");
            var incidentKeys = failures
                .Where(item => !string.IsNullOrWhiteSpace(item.QueueUuid))
                .Select(item => $"download_failed:{item.QueueUuid}")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await _notifications.RaiseGroupedAsync(new NotificationRaiseContext(
                "download_failed",
                summary.Message,
                string.Join("\n", lines))
            {
                Severity = "Warning",
                DedupeKey = $"download_failed:workload:{workloadId}",
                EntityType = "workload",
                EntityId = workloadId,
                Link = "/Activities?tab=downloads-content"
            }, incidentKeys, cancellationToken);
        }
        catch (NotificationPersistenceException)
        {
            _logger.LogWarning("Could not persist the download failure summary for outbound delivery.");
        }
    }

    private async Task<bool> HasActiveDownloadWorkAsync(CancellationToken cancellationToken)
    {
        // A completed queue row can precede the processor's final cleanup. Ownership, including
        // cancellation in flight, must be released before enrichment's idle countdown can begin.
        var databaseActive = await _queueRepository.HasActiveAcquisitionWorkAsync(cancellationToken);
        // A scheduled retry is unfinished download work, even before its due time.
        // Otherwise the idle countdown admits enrichment while the retry sweep is
        // waiting to release the remaining files in this download cycle.
        return databaseActive
            || _cancellationRegistry.HasActiveProcessors
            || await _retryScheduler.HasPendingRetriesAsync(cancellationToken);
    }

    private void UpdateQueueActivityState(DateTimeOffset now, bool hasActiveDownloads)
    {
        if (hasActiveDownloads)
        {
            if (!_wasQueueActive) MarkDownloadWorkloadStarted();
            _wasQueueActive = true;
            if (!IsProtectedEnrichmentPipelineRunning())
            {
                _queueIdleSince = null;
                SetPhase(OrchestrationPhase.Downloading);
            }
            return;
        }

        var queueBecameIdle = _wasQueueActive;
        _wasQueueActive = false;
        if (queueBecameIdle)
        {
            _queueIdleSince = now;
            return;
        }

        _queueIdleSince ??= now;
    }

    private async Task<bool> TryRunRetrySweepAsync(
        bool hasRunnableDownloads,
        CancellationToken cancellationToken)
    {
        // Verification recovery is serialized by its own release gate and no longer waits for
        // worker startup. Released rows re-enter with a fresh pass budget and keep their queued
        // position; pass ordering alone decides when they run.
        var recovery = await PublicApiVerificationRetry.RecoverPendingDetailedAsync(_serviceProvider, cancellationToken);
        if (recovery.Released > 0)
        {
            _queueIdleSince = null;
            SetPhase(OrchestrationPhase.Downloading);
            return true;
        }
        if (recovery.Failed)
        {
            // The verification epoch and failed rows are durable; a later sweep resumes them.
            return false;
        }
        if (hasRunnableDownloads) return false;
        if (!await _retryScheduler.HasPendingRetriesAsync(cancellationToken)) return false;

        // The sweep is compatibility-only: it migrates rows persisted by the removed
        // retry-waiting lifecycle back to the queued state. Ordinary retries requeue
        // immediately on failure and the queue worker's pass ordering decides their turn.

        if (!await _pipelineLock.WaitAsync(0, cancellationToken))
        {
            return false;
        }

        try
        {
            var requeued = await _retryScheduler.RunRetrySweepAsync(cancellationToken);
            if (requeued)
            {
                _queueIdleSince = null;
                SetPhase(OrchestrationPhase.Downloading);
                return true;
            }

            // Nothing was actually due: preserve idle-since and report no work so the
            // orchestrator can proceed to the enrichment pipeline.
            return false;
        }
        finally
        {
            _pipelineLock.Release();
        }
    }

    private async Task<bool> TryRunEnrichmentPipelineAsync(
        DateTimeOffset now,
        bool hasActiveDownloads,
        bool hasPendingPostDownloadEnrichment,
        CancellationToken cancellationToken)
    {
        if (!_pipelineRequested)
        {
            return false;
        }

        if (hasActiveDownloads)
        {
            // Enrichment starts only after the entire active queue has been empty for 15 seconds.
            SetPhase(OrchestrationPhase.Downloading);
            return true;
        }

        var idleSince = _queueIdleSince ?? now;
        if ((DateTimeOffset.UtcNow - idleSince) < _downloadIdleDelay)
        {
            SetPhase(OrchestrationPhase.EnrichmentCountdown, idleSince + _downloadIdleDelay);
            return true;
        }

        if (_autoTagService.HasRunningJobs())
        {
            if (hasPendingPostDownloadEnrichment)
            {
                _ = await TryPauseEnhancementForPendingPipelineAsync(cancellationToken);
            }

            SchedulePendingEnrichmentRecheck(now);
            return true;
        }

        if (!await _pipelineLock.WaitAsync(0, cancellationToken))
        {
            SchedulePendingEnrichmentRecheck(now);
            return true;
        }

        try
        {
            SetPhase(OrchestrationPhase.Enriching);
            bool finalized;
            try
            {
                finalized = await FinalizePipelineRunAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Nothing is running any more: report the actual stage instead of
                // leaving the phase pinned at Enriching, then let shutdown proceed.
                SetPhase(OrchestrationPhase.Idle);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Any failure inside the pipeline (for example a locked library
                // database during ingestion, or a faulting profile resolution)
                // must not escape as a tick failure: the execution gate is
                // released by RunPipelineAsync's finally, durable pending work
                // stays pending, and the phase below reflects reality. The tick
                // loop already treats non-cancellation exceptions as logged,
                // retryable failures; containing them at this seam additionally
                // guarantees the reported stage is corrected before returning.
                _logger.LogWarning(ex, "Post-download enrichment pipeline failed; pending work remains queued for retry.");
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    ErrorLogLevel,
                    $"Automation: post-download enrichment pipeline failed ({ex.Message}); pending items will be retried."));
                finalized = false;
            }

            if (!finalized)
            {
                try
                {
                    if (await RearmPendingPipelineIfNeededAsync(cancellationToken))
                    {
                        return true;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    SetPhase(OrchestrationPhase.Idle);
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not re-evaluate pending post-download work after a pipeline failure; it remains durable for the next tick.");
                }
            }

            SetPhase(OrchestrationPhase.Idle);
            return true;
        }
        finally
        {
            _pipelineLock.Release();
        }
    }

    private async Task<bool> FinalizePipelineRunAsync(CancellationToken cancellationToken)
    {
        var enrichmentCompleted = await RunPipelineAsync(cancellationToken);
        if (!enrichmentCompleted)
        {
            return false;
        }

        var finishedAt = DateTimeOffset.UtcNow;
        _lastEnrichmentFinishedUtc = finishedAt;
        if (_enhancementInterruptedByEnrichment)
        {
            _enhancementResumeNotBeforeUtc ??= finishedAt.Add(EnhancementResumeDelay);
            _enhancementResumeAwaitingPipelineCompletion = true;
        }

        SaveOrchestrationRuntimeState();
        return true;
    }

    private void SchedulePendingEnrichmentRecheck(DateTimeOffset now)
    {
        var idleSince = _queueIdleSince ?? now;
        var targetUtc = idleSince + _downloadIdleDelay;
        if (targetUtc <= now)
        {
            targetUtc = now.Add(_downloadIdleDelay);
        }

        SetPhase(OrchestrationPhase.EnrichmentCountdown, targetUtc);
    }

    private async Task<bool> RearmPendingPipelineIfNeededAsync(CancellationToken cancellationToken)
    {
        if (await HasActiveDownloadWorkAsync(cancellationToken))
        {
            _queueIdleSince = null;
            SetPhase(OrchestrationPhase.Downloading);
            return true;
        }

        if (!await HasPendingPostDownloadEnrichmentAsync(cancellationToken))
        {
            return false;
        }

        var idleSince = DateTimeOffset.UtcNow;
        _pipelineRequested = true;
        _queueIdleSince = idleSince;
        SetPhase(OrchestrationPhase.EnrichmentCountdown, idleSince + _downloadIdleDelay);
        return true;
    }

    private async Task<bool> RunPipelineAsync(CancellationToken cancellationToken)
    {
        _postDownloadPipelineInProgress = true;
        var allGroupsFinalized = true;
        try
        {
            var context = await PreparePipelineRunContextAsync(cancellationToken);
            if (context is null)
            {
                // Zero pending groups are trivially finalized (for example after a
                // restart correctly excludes already-completed rows). Other null
                // reasons (downloads became active again) still have pending work
                // and report not-finalized so the caller rearms the countdown.
                return !await HasPendingPostDownloadEnrichmentAsync(cancellationToken);
            }

            foreach (var group in context.Groups)
            {
                var enrichmentResult = ResolveReusableEnrichmentResult(group);
                if (enrichmentResult is null)
                {
                    await _queueRepository.SetEnrichmentStatusAsync(
                        group.PendingQueueUuids,
                        EnrichmentStatusRunning,
                        cancellationToken);
                    enrichmentResult = await RunPipelineEnrichmentAsync(context, group, cancellationToken);
                    await ApplyGroupEnrichmentStatusAsync(group, enrichmentResult.Status, cancellationToken);
                }

                if (!IsFinalizationAllowed(enrichmentResult.Status))
                {
                    await MarkPostDownloadFinalizationPendingAsync(group, cancellationToken);
                    _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                        DateTimeOffset.UtcNow,
                        WarningLogLevel,
                        $"Automation: post-download enrichment did not finish for destination folder {group.DestinationFolderId} (enrichment status={enrichmentResult.Status}); move left pending so this destination group can retry."));
                    allGroupsFinalized = false;
                    continue;
                }

                var finalizationCompleted = await RunPostDownloadFinalizationAsync(
                    context,
                    group,
                    enrichmentResult,
                    cancellationToken);

                if (finalizationCompleted)
                {
                    try
                    {
                        await RunPostAutoTagStagesAsync(group, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException
                        && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                    {
                        // Post-finalization stages (direct re-ingestion, vibe signal)
                        // are hardening after a successful finalization. Their failure
                        // must not abort the group or skip completion-marker
                        // persistence below; finalization itself already completed.
                        _logger.LogWarning(ex, "Post-download AutoTag stages failed for destination folder {DestinationFolderId} after successful finalization.", group.DestinationFolderId);
                    }
                }

                if (finalizationCompleted)
                {
                    await PersistPipelineCompletionMarkersAsync(context, group, cancellationToken);
                }
                else
                {
                    allGroupsFinalized = false;
                }
            }

            return allGroupsFinalized;
        }
        finally
        {
            _postDownloadPipelineInProgress = false;
            _queueWakeSignal.Pulse();
        }
    }

    private async Task<bool> ResumePausedEnhancementAsync(CancellationToken cancellationToken)
    {
        var resumeFolderIds = await ConsumeEnhancementResumeFoldersAsync(cancellationToken);
        if (resumeFolderIds.Count == 0)
        {
            return false;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: resuming paused enhancement for folder(s): {string.Join(", ", resumeFolderIds)}."));
        await _notifications.TryRaiseAsync(new NotificationRaiseContext(
            "run_resumed",
            "Enhancement run resumed",
            $"The download pipeline settled; resuming enhancement for folder(s) {string.Join(", ", resumeFolderIds)}.")
        {
            Severity = "Info",
            DedupeKey = $"run_resumed:{string.Join(",", resumeFolderIds)}",
            EntityType = "folder",
            EntityId = resumeFolderIds.FirstOrDefault()
        }, _logger);

        var pausedAgain = await RunEnhancementStageAsync(
            forceRunEvenIfNotDue: true,
            sourceLabel: "resume",
            quietWhenNoDue: false,
            restrictedFolderIds: resumeFolderIds,
            cancellationToken: cancellationToken);

        if (pausedAgain)
        {
            _pipelineRequested = true;
            _queueIdleSince = null;
        }
        else
        {
            _enhancementResumeAwaitingPipelineCompletion = false;
            _enhancementInterruptedByEnrichment = false;
            _enhancementResumeNotBeforeUtc = null;
            SaveOrchestrationRuntimeState();
        }

        return pausedAgain;
    }

    private async Task<PipelineRunContext?> PreparePipelineRunContextAsync(CancellationToken cancellationToken)
    {
        var pipelineStartedAt = DateTimeOffset.UtcNow;
        _pipelineRequested = false;
        _enhancementPauseRequested = false;

        if (await HasActiveDownloadWorkAsync(cancellationToken))
        {
            _logger.LogInformation("Orchestration skipped: downloads became active again.");
            return null;
        }

        if (!TryResolveDownloadEnrichmentRoot(out var downloadRootPath, out var error))
        {
            _logger.LogWarning("Orchestration skipped: {Reason}", error);
            return null;
        }

        var profileContext = await BuildAutomationProfileContextAsync(cancellationToken);
        var pendingItems = await GetPendingPostDownloadItemsAsync(cancellationToken, profileContext.FoldersById);
        pendingItems = await CloseCompletedItemsWithoutStagingFilesAsync(pendingItems, downloadRootPath, cancellationToken);
        if (pendingItems.Count == 0)
        {
            _logger.LogInformation("Orchestration skipped: no AutoTag-eligible completed downloads found.");
            return null;
        }

        var groups = BuildPipelineWorkGroups(profileContext, pendingItems, downloadRootPath);
        if (groups.Count == 0)
        {
            _logger.LogWarning("Orchestration skipped: no completed download groups had a valid AutoTag profile and candidate source files.");
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Orchestration queued {PendingCount} completed download task(s) for post-download enrichment.",
                pendingItems.Count);
        }

        return new PipelineRunContext(
            pipelineStartedAt,
            downloadRootPath,
            groups);
    }

    private async Task<List<DownloadQueueItem>> CloseCompletedItemsWithoutStagingFilesAsync(
        List<DownloadQueueItem> pendingItems,
        string downloadRootPath,
        CancellationToken cancellationToken)
    {
        if (pendingItems.Count == 0)
        {
            return pendingItems;
        }

        var remaining = new List<DownloadQueueItem>(pendingItems.Count);
        var closedMarkers = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in pendingItems)
        {
            if (HasExistingSourceUnderRoot(item, downloadRootPath))
            {
                remaining.Add(item);
                continue;
            }

            if (IsFinalizationRecoveryItem(item)
                && await _downloadMoveService.CanResumeFinalizationAsync(item, downloadRootPath, cancellationToken))
            {
                remaining.Add(item);
                continue;
            }

            if (HasVerifiedFinalDestination(item, downloadRootPath))
            {
                // A destination file on disk proves movement, not ingestion. Only
                // settle the row once the destination files are verified in the
                // library DB (and the watchlist outbox is persisted); otherwise it
                // stays pending work for the next pipeline cycle.
                if (await TryVerifyAlreadyMovedDestinationAsync(item, cancellationToken))
                {
                    var marker = BuildCompletionMarker(item);
                    if (!string.IsNullOrWhiteSpace(marker))
                    {
                        closedMarkers[marker] = item.UpdatedAt;
                    }
                    continue;
                }

                remaining.Add(item);
                continue;
            }

            await _queueRepository.MarkMoveFailedAsync(item.QueueUuid, cancellationToken);
            await _queueRepository.SetEnrichmentStatusAsync(item.QueueUuid, EnrichmentStatusNotRequired, cancellationToken);
            var unrecoverableMarker = BuildCompletionMarker(item);
            if (!string.IsNullOrWhiteSpace(unrecoverableMarker))
            {
                closedMarkers[unrecoverableMarker] = item.UpdatedAt;
            }
            var attempts = _stagingCloseAttempts.AddOrUpdate(
                item.QueueUuid,
                1,
                static (_, existing) => existing + 1);
            if (attempts >= StagingCloseBlockedThreshold)
            {
                // Park permanently: the resurrection sweep (NormalizeCompletedFinalizationStatusesAsync)
                // only resets moved/not_required/failed, so "blocked" stays terminal and the item
                // finally leaves the pending set instead of erroring every sweep.
                await _queueRepository.MarkMoveBlockedAsync(item.QueueUuid, cancellationToken);
                await _queueRepository.SetEnrichmentStatusAsync(item.QueueUuid, EnrichmentStatusNotRequired, cancellationToken);
                _stagingCloseAttempts.TryRemove(item.QueueUuid, out _);
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    WarningLogLevel,
                    $"Automation: completed download {item.QueueUuid} repeatedly lost its staging artifact ({attempts} sweep(s)); parked as blocked so the pipeline can settle."));
                await _notifications.TryRaiseAsync(new NotificationRaiseContext(
                    "download_blocked",
                    "Download parked: staging artifact missing",
                    $"Completed download {item.QueueUuid} lost its staging artifact before finalization and could not be recovered. It was parked as blocked.")
                {
                    Severity = "Warning",
                    DedupeKey = $"download_blocked:{item.QueueUuid}",
                    EntityType = "download",
                    EntityId = item.QueueUuid
                }, _logger);
            }
            else
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    ErrorLogLevel,
                    $"Automation: completed download {item.QueueUuid} lost its staging artifact before enrichment/finalization and has no verified library destination; closing it so the pipeline can settle."));
            }
        }

        if (closedMarkers.Count > 0)
        {
            MarkCompletedItemsAsProcessed(closedMarkers);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: closed {closedMarkers.Count} completed download item(s) whose staging files were already finalized."));
        }

        return remaining;
    }

    private static bool HasVerifiedFinalDestination(DownloadQueueItem item, string downloadRootPath)
    {
        if (string.IsNullOrWhiteSpace(item.FinalDestinationsJson))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(item.FinalDestinationsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var source = property.Name;
                var destination = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(destination)
                    || string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)
                    || IsPathWithinScope(destination, downloadRootPath))
                {
                    continue;
                }

                var destinationIo = DownloadPathResolver.ResolveIoPath(destination);
                if (!string.IsNullOrWhiteSpace(destinationIo) && File.Exists(destinationIo))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private async Task<PipelineEnrichmentResult> RunPipelineEnrichmentAsync(
        PipelineRunContext context,
        PipelineWorkGroup group,
        CancellationToken cancellationToken)
    {
        if (group.Stages.HasEnrichment)
        {
            return await RunPostDownloadEnrichmentAsync(
                group.AutomationConfigJson,
                group.AutomationProfile,
                context.DownloadRootPath,
                group.DestinationFolderId,
                group.SourceFilePaths,
                group.RunIntent,
                cancellationToken);
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: post-download enrichment skipped for destination folder {group.DestinationFolderId} (no enrichment tags configured)."));
        return new PipelineEnrichmentResult("skipped_no_enrichment_tags", SafeToContinue: true, SafeToPersist: true);
    }

    private async Task<PipelineEnrichmentResult> RunPostDownloadEnrichmentAsync(
        string automationConfigJson,
        TaggingProfile? automationProfile,
        string downloadRootPath,
        long destinationFolderId,
        IReadOnlyCollection<string> sourceFilePaths,
        string runIntent,
        CancellationToken cancellationToken)
    {
        if (sourceFilePaths.Count == 0)
        {
            return new PipelineEnrichmentResult(AutoTagLiterals.SkippedStatus, SafeToContinue: true, SafeToPersist: true);
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: post-download enrichment starting for destination folder {destinationFolderId} ({downloadRootPath})."));

        AutoTagJob? enrichmentJob = null;
        try
        {
            _taggingInProgress = true;
            var enrichmentConfig = AddDestinationFolderScope(
                ClearEnhancementTags(automationConfigJson),
                destinationFolderId,
                downloadRootPath);
            enrichmentJob = await _autoTagService.StartJob(
                downloadRootPath,
                enrichmentConfig,
                new AutoTagService.StartJobOptions(
                    Trigger: AutoTagLiterals.AutomationTrigger,
                    ProfileId: automationProfile?.Id,
                    ProfileName: automationProfile?.Name,
                    RunIntent: runIntent));
            if (enrichmentJob == null)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    $"Automation: post-download enrichment skipped for destination folder {destinationFolderId} because downloads are active."));
                return new PipelineEnrichmentResult("skipped_downloads_active", SafeToContinue: false, SafeToPersist: false);
            }

            await WaitForJobCompletionAsync(enrichmentJob, cancellationToken);
        }
        finally
        {
            _taggingInProgress = false;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: enrichment finished for destination folder {destinationFolderId} (status={enrichmentJob?.Status ?? "skipped"})."));

        return ResolvePipelineEnrichmentResult(enrichmentJob);
    }

    private static string AddDestinationFolderScope(string configJson, long folderId, string rootPath)
    {
        var root = JsonNode.Parse(configJson) as JsonObject
            ?? throw new InvalidOperationException("AutoTag profile config is invalid.");
        root["destinationFolderId"] = folderId;
        root["destinationFolderScopes"] = new JsonArray(new JsonObject
        {
            ["id"] = folderId,
            ["rootPath"] = Path.GetFullPath(rootPath)
        });
        return root.ToJsonString(ScheduleJsonOptions);
    }

    private async Task<bool> RunPostDownloadFinalizationAsync(
        PipelineRunContext context,
        PipelineWorkGroup group,
        PipelineEnrichmentResult enrichmentResult,
        CancellationToken cancellationToken)
    {
        foreach (var queueUuid in group.PendingQueueUuids)
        {
            await _queueRepository.MarkMoveRunningAsync(queueUuid, cancellationToken);
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: post-download finalization starting for destination folder {group.DestinationFolderId} (enrichment status={enrichmentResult.Status})."));

        try
        {
            var technicalUpgrade = ResolveTechnicalUpgradeFinalization(group.PendingItems);
            if (technicalUpgrade.IsTechnicalUpgrade)
            {
                if (technicalUpgrade.SourceAudioPaths.Count == 0)
                {
                    throw new InvalidOperationException(
                        "Technical quality upgrade is missing its indexed source-file identity.");
                }
                var missingOriginal = technicalUpgrade.SourceAudioPaths
                    .FirstOrDefault(path => !File.Exists(path));
                if (!string.IsNullOrWhiteSpace(missingOriginal))
                {
                    throw new InvalidOperationException(
                        $"Technical quality upgrade source file is no longer indexed on disk: {missingOriginal}");
                }
            }
            var summary = await _downloadMoveService.MoveForRootWithSummaryAsync(
                context.DownloadRootPath,
                new AutoTagOrganizerOptions
                {
                    BatchScopedFilesOnly = true,
                    ResolveSameTrackQualityConflicts = true,
                    RequireIncomingQualityReplacement = technicalUpgrade.IsTechnicalUpgrade,
                    DuplicateConflictPolicy = technicalUpgrade.IsTechnicalUpgrade
                        ? AutoTagOrganizerOptions.DuplicateConflictMoveToDuplicates
                        : AutoTagOrganizerOptions.DuplicateConflictKeepBest,
                    DuplicatesFolderName = technicalUpgrade.DuplicatesFolderName
                },
                group.SourceFilePaths,
                Array.Empty<string>(),
                cancellationToken);

            var sourceFilesRemain = HasExistingGroupSourceFiles(group);
            if (summary.FailedCount > 0 || !string.IsNullOrWhiteSpace(summary.Error))
            {
                await MarkPostDownloadFinalizationFailedAsync(group, cancellationToken);
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    ErrorLogLevel,
                    $"Automation: post-download finalization failed for destination folder {group.DestinationFolderId} (moved={summary.MovedCount}, skipped={summary.SkippedCount}, failed={summary.FailedCount}, error={summary.Error ?? "none"})."));
                return false;
            }

            if (summary.MovedCount == 0
                && summary.SkippedCount == 0
                && summary.ChangedFilePaths.Count == 0
                && sourceFilesRemain)
            {
                await MarkPostDownloadFinalizationFailedAsync(group, cancellationToken);
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    ErrorLogLevel,
                    $"Automation: post-download finalization failed for destination folder {group.DestinationFolderId} (no files were moved or finalized)."));
                return false;
            }

            // Verify ingestion before any terminal marking — including the
            // not-required branch below. A retry cycle whose files already moved
            // in an earlier cycle must still prove they are indexed before it may
            // call finalization complete; unverified files stay durable pending.
            if (!await IngestMovedFilesBeforeWatchlistFinalizationAsync(group, summary.ChangedFilePaths, cancellationToken))
            {
                // The files moved but ingestion is not verified yet: this is durable
                // pending work for a later pipeline pass, not a terminal failure and
                // not a completed finalization.
                await MarkPostDownloadFinalizationPendingAsync(group, cancellationToken);
                return false;
            }

            if (!sourceFilesRemain && summary.MovedCount == 0 && summary.ChangedFilePaths.Count == 0)
            {
                await MarkPostDownloadFinalizationNotRequiredAsync(group, cancellationToken);
            }
            else
            {
                if (technicalUpgrade.IsTechnicalUpgrade)
                {
                    await _downloadMoveService.QuarantineReplacedEnhancementSourcesAsync(
                        group.DestinationFolderId,
                        technicalUpgrade.SourceAudioPaths,
                        summary.ChangedFilePaths,
                        technicalUpgrade.DuplicatesFolderName,
                        cancellationToken);
                    await RemoveQuarantinedEnhancementSourcesFromIndexAsync(group, cancellationToken);
                }

                await PersistWatchlistFinalizationOutboxAsync(
                    group,
                    summary.ChangedFilePaths,
                    cancellationToken);

                // Ingestion verified the destination files above, so this is the
                // terminal marking: "verified", not the move service's intermediate
                // "moved". Without it, a group the move service did not transition
                // would stay in "running" and re-enter pending work on every pass.
                foreach (var queueUuid in group.PendingQueueUuids)
                {
                    await _queueRepository.MarkMoveVerifiedAsync(queueUuid, cancellationToken);
                }
            }

            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: post-download finalization completed for destination folder {group.DestinationFolderId} (moved={summary.MovedCount}, skipped={summary.SkippedCount}, failed={summary.FailedCount})."));
            return true;
        }
        catch (OperationCanceledException)
        {
            // Best effort: if the database is the thing that failed/cancelled, the
            // marking attempt must not replace the cancellation or strand the group
            // in "running" — a running item is still pending work and is retried.
            try
            {
                await MarkPostDownloadFinalizationPendingAsync(group, CancellationToken.None);
            }
            catch (Exception markEx) when (markEx is not OperationCanceledException)
            {
                _logger.LogWarning(markEx, "Could not mark post-download finalization pending after cancellation for destination folder {DestinationFolderId}; the item remains pending for recovery.", group.DestinationFolderId);
            }
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                // Recoverable failures (contention, a broken ingestion repository,
                // transient IO) leave durable pending work for the next pipeline
                // pass instead of a terminal failure mark; only unrecoverable
                // faults are recorded as failed.
                if (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                {
                    await MarkPostDownloadFinalizationPendingAsync(group, cancellationToken);
                }
                else
                {
                    await MarkPostDownloadFinalizationFailedAsync(group, cancellationToken);
                }
            }
            catch (Exception markEx) when (markEx is not OperationCanceledException)
            {
                _logger.LogWarning(markEx, "Could not mark post-download finalization state for destination folder {DestinationFolderId}; the item remains pending for retry.", group.DestinationFolderId);
            }
            _logger.LogWarning(ex, "Post-download finalization failed for destination folder {DestinationFolderId}.", group.DestinationFolderId);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                $"Automation: post-download finalization failed for destination folder {group.DestinationFolderId} ({ex.Message})."));
            return false;
        }
    }

    private static (bool IsTechnicalUpgrade, string DuplicatesFolderName, IReadOnlyList<string> SourceAudioPaths)
        ResolveTechnicalUpgradeFinalization(
        IReadOnlyList<DownloadQueueItem> items)
    {
        var sourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? duplicatesFolderName = null;
        var foundTechnicalUpgrade = false;
        foreach (var item in items)
        {
            var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
            var operation = payload["EnhancementOperation"]?.ToString()
                ?? payload["enhancementOperation"]?.ToString();
            if (!string.Equals(operation, "technical-quality-upgrade", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foundTechnicalUpgrade = true;
            var sourcePath = payload["EnhancementSourceAudioPath"]?.ToString()
                ?? payload["enhancementSourceAudioPath"]?.ToString();
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                sourcePaths.Add(sourcePath.Trim());
            }
            duplicatesFolderName ??= payload["EnhancementDuplicatesFolderName"]?.ToString()
                ?? payload["enhancementDuplicatesFolderName"]?.ToString();
        }

        return !foundTechnicalUpgrade
            ? (false, DuplicateCleanerService.DuplicatesFolderName, Array.Empty<string>())
            : (
                true,
                string.IsNullOrWhiteSpace(duplicatesFolderName)
                    ? DuplicateCleanerService.DuplicatesFolderName
                    : duplicatesFolderName.Trim(),
                sourcePaths.ToList());
    }

    private async Task RemoveQuarantinedEnhancementSourcesFromIndexAsync(
        PipelineWorkGroup group,
        CancellationToken cancellationToken)
    {
        var removedSourcePaths = group.PendingItems
            .Select(item => QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson))
            .Select(payload => payload["EnhancementSourceAudioPath"]?.ToString()
                ?? payload["enhancementSourceAudioPath"]?.ToString())
            .Where(path => !string.IsNullOrWhiteSpace(path) && !File.Exists(path))
            .Select(path => path!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (removedSourcePaths.Count == 0)
        {
            return;
        }

        await _libraryRepository.RemoveLocalAudioFilesByPathAsync(
            group.DestinationFolderId,
            removedSourcePaths,
            cancellationToken);
    }

    /// <summary>
    ///     Recovery for rows interrupted after movement: the destination files exist
    ///     (proven by <see cref="HasVerifiedFinalDestination"/>) but ingestion was
    ///     never verified. Verifies the destination files against the library DB and,
    ///     only on success, persists the watchlist outbox and writes the terminal
    ///     "verified" move state. Returns false (leaving the row pending) when the
    ///     destinations cannot be verified yet.
    /// </summary>
    private async Task<bool> TryVerifyAlreadyMovedDestinationAsync(
        DownloadQueueItem item,
        CancellationToken cancellationToken)
    {
        if (!item.DestinationFolderId.HasValue || string.IsNullOrWhiteSpace(item.QueueUuid))
        {
            return false;
        }

        // Required outputs are the recorded final destinations (values, not the
        // obsolete staging keys), kept whole: a destination that no longer exists
        // must remain part of the obligation and fail verification below instead
        // of being filtered into a successful partial verification.
        var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectFinalDestinationJsonPaths(item.FinalDestinationsJson, candidatePaths);
        var destinationAudioPaths = candidatePaths
            .Where(static path => !string.IsNullOrWhiteSpace(path) && KnownLibraryFilePathSet.IsAudioFile(path))
            .Select(static path => DownloadPathResolver.ResolveIoPath(path) ?? path)
            .Select(NormalizePathScope)
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (destinationAudioPaths.Count == 0)
        {
            return false;
        }

        var filesByFolder = new Dictionary<long, List<string>>
        {
            [item.DestinationFolderId.Value] = destinationAudioPaths
        };
        Dictionary<string, (long FolderId, List<string> Paths)> watchlistRegistrations;
        try
        {
            watchlistRegistrations = await RegisterWatchlistPathsBeforeIngestionAsync(
                [item], filesByFolder, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Watchlist Plex handoff registration failed before ingestion for already-moved download {QueueUuid}; it remains pending.", item.QueueUuid);
            return false;
        }

        KnownLibraryFileIngestionService.KnownFileIngestionSummary ingestion;
        try
        {
            ingestion = await _knownFileIngestionService.IngestAndVerifyAsync(
                filesByFolder,
                cancellationToken,
                suppressPlexRefreshPaths: FlattenRegisteredWatchlistPaths(watchlistRegistrations),
                origin: KnownLibraryFileIngestionOrigin.CompletedDownload);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Already-moved destination verification failed for download {QueueUuid}; it remains pending.", item.QueueUuid);
            return false;
        }

        if (!ingestion.IsComplete)
        {
            return false;
        }

        if (!await MarkRegisteredWatchlistPathsPromotableAsync(watchlistRegistrations, cancellationToken))
        {
            return false;
        }

        try
        {
            var group = new PipelineWorkGroup(
                item.DestinationFolderId.Value,
                null!,
                string.Empty,
                new AutoTagStages(false, false),
                [item],
                [item.QueueUuid],
                [],
                new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase));
            await PersistWatchlistFinalizationOutboxAsync(group, destinationAudioPaths, cancellationToken);
            await _queueRepository.MarkMoveVerifiedAsync(item.QueueUuid, cancellationToken);
            // Preserve completed enrichment evidence; only settle the enrichment
            // state when it never ran (matching the previous already-finalized close).
            var enrichmentStatus = item.EnrichmentStatus?.Trim().ToLowerInvariant();
            if (enrichmentStatus is not (EnrichmentStatusCompleted or EnrichmentStatusNotRequired))
            {
                await _queueRepository.SetEnrichmentStatusAsync(item.QueueUuid, EnrichmentStatusNotRequired, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Already-moved destination settlement failed for download {QueueUuid}; it remains pending.", item.QueueUuid);
            return false;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: verified already-moved destination ingestion for completed download {item.QueueUuid} ({destinationAudioPaths.Count} file(s)); marked verified."));
        return true;
    }

    private async Task<bool> IngestMovedFilesBeforeWatchlistFinalizationAsync(
        PipelineWorkGroup group,
        List<string> changedFilePaths,
        CancellationToken cancellationToken)
    {
        var movedFilesByDestination = await GetRecentMovedAudioFilesByDestinationAsync(
            group.PendingQueueUuids,
            cancellationToken);
        // The move summary's changed paths are required outputs of this move and
        // stay in the verification obligation even when the queue-row lookup
        // resolved only a subset (or none) of them: merge them into the group
        // destination bucket instead of using them only as an empty fallback.
        if (group.DestinationFolderId > 0 && changedFilePaths.Count > 0)
        {
            var bucket = movedFilesByDestination.TryGetValue(group.DestinationFolderId, out var existing)
                ? existing
                : new List<string>();
            movedFilesByDestination[group.DestinationFolderId] = bucket
                .Concat(changedFilePaths)
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var changedFileCount = movedFilesByDestination.Sum(pair => pair.Value.Count);
        if (changedFileCount <= 0)
        {
            return true;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: verifying direct library DB ingestion for {changedFileCount} finalized file(s) before watchlist sync."));

        Dictionary<string, (long FolderId, List<string> Paths)> watchlistRegistrations;
        try
        {
            watchlistRegistrations = await RegisterWatchlistPathsBeforeIngestionAsync(
                group.PendingItems, movedFilesByDestination, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Watchlist Plex handoff registration failed before ingestion for destination folder {DestinationFolderId}; finalization stays pending.", group.DestinationFolderId);
            return false;
        }

        KnownLibraryFileIngestionService.KnownFileIngestionSummary ingestion;
        try
        {
            ingestion = await _knownFileIngestionService.IngestAndVerifyAsync(
                movedFilesByDestination,
                cancellationToken,
                suppressPlexRefreshPaths: FlattenRegisteredWatchlistPaths(watchlistRegistrations),
                origin: KnownLibraryFileIngestionOrigin.CompletedDownload);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Contention or failure inside ingestion (for example a locked library
            // database) blocks this finalization without completing it: the caller
            // keeps the group pending for a later pass instead of stranding the
            // pipeline on an exception.
            _logger.LogWarning(ex, "Known-file ingestion failed before watchlist finalization for destination folder {DestinationFolderId}.", group.DestinationFolderId);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                $"Automation: post-download finalization blocked because known-file ingestion failed ({ex.Message})."));
            return false;
        }

        if (ingestion.IsComplete)
        {
            return await MarkRegisteredWatchlistPathsPromotableAsync(
                watchlistRegistrations, cancellationToken);
        }

        if (ingestion.MissingFilePaths.Count == 0 && ingestion.HousekeepingIncomplete)
        {
            // Tracks are verified in the library, but the media-server refresh work
            // could not be durably retained. Keeping the group pending retains that
            // work for the next pass; the execution gate is still released by the
            // pipeline finally, so downloads are not blocked by it.
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                "Automation: post-download finalization blocked because media-server refresh work could not be retained in the outbox after verified ingestion."));
            return false;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            ErrorLogLevel,
            $"Automation: post-download finalization blocked because {ingestion.MissingFilePaths.Count} finalized audio file(s) were not ingested into the library DB."));
        foreach (var missingPath in ingestion.MissingFilePaths.Take(10))
        {
            _logger.LogWarning("Finalized file was not ingested into library DB before watchlist sync: {Path}", missingPath);
        }

        return false;
    }

    /// <summary>
    /// Registers watchlist-owned final paths durably before ingestion so the Plex
    /// refresh for exactly those paths is deferred to the finalization handoff.
    /// Returns queue UUID → (destination folder, owned paths) for registered items.
    /// A failed marker write throws: callers must not silently fall back to an
    /// ordinary Plex scan for a watchlist path.
    /// </summary>
    private async Task<Dictionary<string, (long FolderId, List<string> Paths)>> RegisterWatchlistPathsBeforeIngestionAsync(
        IReadOnlyList<DownloadQueueItem> items,
        IReadOnlyDictionary<long, List<string>> filesByFolder,
        CancellationToken cancellationToken)
    {
        var registered = new Dictionary<string, (long FolderId, List<string> Paths)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.QueueUuid) || !item.DestinationFolderId.HasValue)
            {
                continue;
            }

            var folderId = item.DestinationFolderId.Value;
            if (!filesByFolder.TryGetValue(folderId, out var bucket) || bucket.Count == 0)
            {
                continue;
            }

            var claims = await _libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
                item.QueueUuid, status: null, cancellationToken);
            var owned = claims.Count > 0
                || WatchlistFinalizationService.PayloadHasWatchlistContext(item.PayloadJson);
            if (!owned)
            {
                continue;
            }

            var bucketSet = new HashSet<string>(bucket, StringComparer.OrdinalIgnoreCase);
            var itemPaths = DownloadQueueRepository.GetExistingMaterializedFilePaths(item)
                .Where(path => bucketSet.Contains(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var paths = itemPaths.Count > 0 ? itemPaths : bucket;
            var ownedPaths = await _libraryRepository.RegisterWatchlistFinalizedPathsBeforeIngestionAsync(
                item.QueueUuid,
                item.PayloadJson,
                paths,
                folderId,
                ownershipConfirmedByCaller: true,
                cancellationToken);
            if (ownedPaths.Count > 0)
            {
                registered[item.QueueUuid] = (folderId, ownedPaths.ToList());
            }
        }

        return registered;
    }

    private async Task<bool> MarkRegisteredWatchlistPathsPromotableAsync(
        Dictionary<string, (long FolderId, List<string> Paths)> registered,
        CancellationToken cancellationToken)
    {
        foreach (var (queueUuid, registration) in registered)
        {
            var promotable = await _libraryRepository.MarkWatchlistPlexHandoffPromotableAsync(
                queueUuid, registration.FolderId, registration.Paths, cancellationToken);
            if (!promotable)
            {
                _logger.LogWarning(
                    "Watchlist Plex handoff for queue {QueueUuid} is not promotable yet; finalization stays pending for ingestion recovery.",
                    queueUuid);
                return false;
            }
        }

        return true;
    }

    private static List<string> FlattenRegisteredWatchlistPaths(
        Dictionary<string, (long FolderId, List<string> Paths)> registered)
        => registered.Values
            .SelectMany(static registration => registration.Paths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private async Task PersistWatchlistFinalizationOutboxAsync(
        PipelineWorkGroup group,
        IReadOnlyList<string> changedFilePaths,
        CancellationToken cancellationToken)
    {
        var queued = false;
        foreach (var item in group.PendingItems)
        {
            var claims = await _libraryRepository.GetPlaylistWatchDownloadClaimsAsync(
                item.QueueUuid,
                status: null,
                cancellationToken);
            if (claims.Count == 0 && !WatchlistFinalizationService.PayloadHasWatchlistContext(item.PayloadJson))
            {
                continue;
            }
            var itemFinalPaths = DownloadQueueRepository.GetExistingMaterializedFilePaths(item);
            if (itemFinalPaths.Count == 0)
            {
                itemFinalPaths = changedFilePaths
                    .Where(static path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            await _libraryRepository.UpsertWatchlistFinalizationOutboxAsync(
                item.QueueUuid,
                item.PayloadJson,
                itemFinalPaths,
                cancellationToken);
            // Destination arrival does not resolve the missing row: it clears only when
            // the file is verified in the library (ingestion/finalization identity link).
            queued |= itemFinalPaths.Count > 0;
        }
        if (queued)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A finished download wakes finalization only. It is not a target-sync trigger:
            // the next Watchlist run (or a stored target id) requests the sync.
            _watchlistRunSignal?.Request(WatchlistWakeReason.Finalization);
        }
    }

    private static bool HasExistingGroupSourceFiles(PipelineWorkGroup group)
    {
        return group.SourceFilePaths.Any(path =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var ioPath = DownloadPathResolver.ResolveIoPath(path);
            return !string.IsNullOrWhiteSpace(ioPath) && File.Exists(ioPath);
        });
    }

    private async Task MarkPostDownloadFinalizationFailedAsync(PipelineWorkGroup group, CancellationToken cancellationToken)
    {
        foreach (var queueUuid in group.PendingQueueUuids)
        {
            await _queueRepository.MarkMoveFailedAsync(queueUuid, cancellationToken);
        }
    }

    private async Task MarkPostDownloadFinalizationPendingAsync(PipelineWorkGroup group, CancellationToken cancellationToken)
    {
        foreach (var queueUuid in group.PendingQueueUuids)
        {
            await _queueRepository.MarkMovePendingAsync(queueUuid, cancellationToken);
        }
    }

    private async Task MarkPostDownloadFinalizationNotRequiredAsync(PipelineWorkGroup group, CancellationToken cancellationToken)
    {
        foreach (var queueUuid in group.PendingQueueUuids)
        {
            await _queueRepository.MarkMoveNotRequiredAsync(queueUuid, cancellationToken);
        }

    }

    private static PipelineEnrichmentResult ResolvePipelineEnrichmentResult(AutoTagJob? enrichmentJob)
    {
        var status = enrichmentJob?.Status ?? "skipped";
        if (string.Equals(status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase))
        {
            return new PipelineEnrichmentResult(status, SafeToContinue: true, SafeToPersist: true);
        }

        if (string.Equals(status, AutoTagLiterals.SkippedStatus, StringComparison.OrdinalIgnoreCase))
        {
            return new PipelineEnrichmentResult(status, SafeToContinue: true, SafeToPersist: false);
        }

        if (string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.CanceledStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.FailedStatus, StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, AutoTagLiterals.ErrorStatus, StringComparison.OrdinalIgnoreCase))
        {
            return new PipelineEnrichmentResult(status, SafeToContinue: false, SafeToPersist: false);
        }

        return new PipelineEnrichmentResult(status, SafeToContinue: false, SafeToPersist: false);
    }

    private async Task ApplyGroupEnrichmentStatusAsync(
        PipelineWorkGroup group,
        string enrichmentResultStatus,
        CancellationToken cancellationToken)
    {
        var mappedStatus = MapEnrichmentResultToQueueStatus(enrichmentResultStatus);
        await _queueRepository.SetEnrichmentStatusAsync(group.PendingQueueUuids, mappedStatus, cancellationToken);
    }

    private static string MapEnrichmentResultToQueueStatus(string? enrichmentResultStatus)
    {
        var normalized = enrichmentResultStatus?.Trim().ToLowerInvariant();
        return normalized switch
        {
            AutoTagLiterals.CompletedStatus => EnrichmentStatusCompleted,
            AutoTagLiterals.SkippedStatus => EnrichmentStatusNotRequired,
            "skipped_no_enrichment_tags" => EnrichmentStatusNotRequired,
            "skipped_downloads_active" => EnrichmentStatusInterrupted,
            "blocked" => EnrichmentStatusInterrupted,
            AutoTagLiterals.CanceledStatus => EnrichmentStatusCanceled,
            AutoTagLiterals.InterruptedStatus => EnrichmentStatusInterrupted,
            AutoTagLiterals.PausedStatus => EnrichmentStatusInterrupted,
            AutoTagLiterals.FailedStatus => EnrichmentStatusFailed,
            AutoTagLiterals.ErrorStatus => EnrichmentStatusFailed,
            _ => EnrichmentStatusFailed
        };
    }

    private static bool IsFinalizationAllowed(string? enrichmentResultStatus)
    {
        var normalized = enrichmentResultStatus?.Trim().ToLowerInvariant();
        return normalized is AutoTagLiterals.CompletedStatus
            or AutoTagLiterals.SkippedStatus
            or "skipped_no_enrichment_tags";
    }

    private async Task<Dictionary<long, List<string>>> GetRecentMovedAudioFilesByDestinationAsync(
        IReadOnlyCollection<string> queueUuids,
        CancellationToken cancellationToken)
    {
        if (queueUuids.Count == 0)
        {
            return new Dictionary<long, List<string>>();
        }

        var queueUuidSet = queueUuids
            .Where(queueUuid => !string.IsNullOrWhiteSpace(queueUuid))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (queueUuidSet.Count == 0)
        {
            return new Dictionary<long, List<string>>();
        }

        var items = await _queueRepository.GetTasksAsync(cancellationToken: cancellationToken);
        var grouped = new Dictionary<long, HashSet<string>>();

        foreach (var item in items)
        {
            if (!TryResolveRecentMovedItem(
                    item.DestinationFolderId,
                    item.Status,
                    item.QueueUuid,
                    item.FinalDestinationsJson,
                    queueUuidSet,
                    out var destinationFolderId,
                    out var candidatePaths))
            {
                continue;
            }

            var files = GetOrCreateDestinationGroup(grouped, destinationFolderId);
            AddEligibleRecentMovedFiles(candidatePaths, files, cancellationToken);
        }

        return grouped.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool TryResolveRecentMovedItem(
        long? sourceDestinationFolderId,
        string? status,
        string? queueUuid,
        string? finalDestinationsJson,
        HashSet<string> queueUuidSet,
        out long destinationFolderId,
        out HashSet<string> candidatePaths)
    {
        destinationFolderId = 0;
        candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!sourceDestinationFolderId.HasValue
            || !string.Equals(status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(queueUuid)
            || !queueUuidSet.Contains(queueUuid))
        {
            return false;
        }

        CollectFinalDestinationJsonPaths(finalDestinationsJson, candidatePaths);
        if (candidatePaths.Count == 0)
        {
            return false;
        }

        destinationFolderId = sourceDestinationFolderId.Value;
        return true;
    }

    private static HashSet<string> GetOrCreateDestinationGroup(
        Dictionary<long, HashSet<string>> grouped,
        long destinationFolderId)
    {
        if (!grouped.TryGetValue(destinationFolderId, out var files))
        {
            files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            grouped[destinationFolderId] = files;
        }

        return files;
    }

    private static void AddEligibleRecentMovedFiles(
        HashSet<string> candidatePaths,
        HashSet<string> files,
        CancellationToken cancellationToken)
    {
        foreach (var candidatePath in candidatePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryResolveEligibleRecentMovedFile(candidatePath, out var normalizedPath))
            {
                files.Add(normalizedPath);
            }
        }
    }

    private static bool TryResolveEligibleRecentMovedFile(string candidatePath, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        var ioPath = DownloadPathResolver.ResolveIoPath(candidatePath);
        if (string.IsNullOrWhiteSpace(ioPath))
        {
            return false;
        }

        normalizedPath = NormalizePathScope(ioPath);
        if (string.IsNullOrWhiteSpace(normalizedPath) || !File.Exists(normalizedPath))
        {
            return false;
        }

        var extension = Path.GetExtension(normalizedPath);
        return !string.IsNullOrWhiteSpace(extension) && StagingAudioExtensions.Contains(extension);
    }

    private bool ShouldDeferEnhancementForDownloadStagingAudio(CancellationToken cancellationToken)
    {
        if (!TryResolveDownloadEnrichmentRoot(out var downloadRootPath, out var error))
        {
            LogStagingEnhancementGate($"download staging root unavailable ({error})");
            return true;
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0
            };

            foreach (var filePath in Directory.EnumerateFiles(downloadRootPath, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DownloadPathResolver.IsUnderTopLevelIncompleteDirectory(downloadRootPath, filePath))
                {
                    continue;
                }

                var extension = Path.GetExtension(filePath);
                if (string.IsNullOrWhiteSpace(extension) || !StagingAudioExtensions.Contains(extension))
                {
                    continue;
                }

                LogStagingEnhancementGate($"unrelated audio file present in download staging; not blocking scheduled enhancement ({filePath})");
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            LogStagingEnhancementScanBypass(ex, $"download staging scan failed ({ex.Message}); scheduled enhancement will continue");
            return false;
        }

        _lastStagingGateLogAt = null;
        _lastStagingGateLogReason = null;
        return false;
    }

    private void LogStagingEnhancementGate(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (string.Equals(reason, _lastStagingGateLogReason, StringComparison.Ordinal)
            && _lastStagingGateLogAt.HasValue
            && now - _lastStagingGateLogAt.Value < StagingGateLogThrottle)
        {
            return;
        }

        _lastStagingGateLogAt = now;
        _lastStagingGateLogReason = reason;

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Automation: staging gate observed ({Reason}).", reason);
        }
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            now,
            "info",
            $"Automation: staging gate observed ({reason})."));
    }

    private void LogStagingEnhancementScanBypass(Exception exception, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (string.Equals(reason, _lastStagingGateLogReason, StringComparison.Ordinal)
            && _lastStagingGateLogAt.HasValue
            && now - _lastStagingGateLogAt.Value < StagingGateLogThrottle)
        {
            return;
        }

        _lastStagingGateLogAt = now;
        _lastStagingGateLogReason = reason;

        _logger.LogWarning(exception, "Automation: staging gate scan failed; scheduled enhancement will continue ({Reason}).", reason);
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            now,
            "warning",
            $"Automation: staging gate scan failed; scheduled enhancement will continue ({reason})."));
    }

    private bool TryResolveDownloadEnrichmentRoot(out string downloadRootPath, out string error)
    {
        return ConfiguredDownloadRootResolver.TryResolve(
            _settingsService,
            "download location",
            "download location is not configured.",
            out downloadRootPath,
            out error);
    }

    private async Task RunPostAutoTagStagesAsync(PipelineWorkGroup group, CancellationToken cancellationToken)
    {
        var movedFilesByDestination = await GetRecentMovedAudioFilesByDestinationAsync(
            group.PendingQueueUuids,
            cancellationToken);
        var changedFolderIds = movedFilesByDestination.Keys
            .Where(folderId => folderId > 0)
            .OrderBy(folderId => folderId)
            .ToList();
        if (changedFolderIds.Count == 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                "Automation: post-download direct library ingestion skipped (no moved library files detected)."));
            return;
        }

        var changedFileCount = movedFilesByDestination.Sum(pair => pair.Value.Count);
        if (changedFileCount <= 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                "Automation: post-download direct library ingestion skipped (no moved library file paths detected)."));
            return;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: post-download direct library ingestion starting for {changedFileCount} file(s) in folder(s): {string.Join(", ", changedFolderIds)}."));

        // The required ingestion already succeeded inside finalization; this second
        // pass is post-tagging hardening plus the vibe-analysis signal. Its failure
        // (for example database contention) must not abort the pipeline or strand
        // completion-marker persistence for a successfully finalized group.
        Dictionary<string, (long FolderId, List<string> Paths)> watchlistRegistrations;
        try
        {
            watchlistRegistrations = await RegisterWatchlistPathsBeforeIngestionAsync(
                group.PendingItems, movedFilesByDestination, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Post-finalization hardening must not abort the pipeline; the required
            // finalization ingestion already owns the durable handoff for watchlist
            // groups. Skip the repeat pass rather than risk an unguarded Plex enqueue.
            _logger.LogWarning(ex, "Watchlist Plex handoff registration failed in post-download ingestion for folder(s): {FolderIds}.", string.Join(", ", changedFolderIds));
            return;
        }

        KnownLibraryFileIngestionService.KnownFileIngestionSummary ingestion;
        try
        {
            ingestion = await _knownFileIngestionService.IngestAndVerifyAsync(
                movedFilesByDestination,
                cancellationToken,
                suppressPlexRefreshPaths: FlattenRegisteredWatchlistPaths(watchlistRegistrations),
                origin: KnownLibraryFileIngestionOrigin.CompletedDownload);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Post-download direct library ingestion failed after finalization for folder(s): {FolderIds}.", string.Join(", ", changedFolderIds));
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                $"Automation: post-download direct library ingestion failed ({ex.Message}); finalization already verified these files, so the group is not re-opened."));
            return;
        }

        if (!ingestion.IsComplete)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                $"Automation: post-download direct library ingestion incomplete; {ingestion.MissingFilePaths.Count} finalized audio file(s) are missing from the library DB."));
            return;
        }

        if (!await MarkRegisteredWatchlistPathsPromotableAsync(watchlistRegistrations, cancellationToken))
        {
            _logger.LogWarning("Watchlist Plex handoff registrations were not promotable after post-download ingestion for folder(s): {FolderIds}.", string.Join(", ", changedFolderIds));
        }

        var vibeSettings = await _vibeSettingsStore.LoadAsync();
        if (vibeSettings.Enabled)
        {
            bool signaled;
            try
            {
                signaled = await _analysisService.TrySignalBackgroundAnalysisAsync(Math.Clamp(vibeSettings.BatchSize, 10, 500));
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                && DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                _logger.LogWarning(ex, "Vibe analysis signal failed after direct library ingestion.");
                return;
            }
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                signaled ? "info" : "warning",
                signaled
                    ? "Automation: vibe analysis signaled after direct library ingestion completed."
                    : "Automation: vibe analysis signal skipped because analysis is already running or queued."));
        }
        else
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                "Automation: vibe analysis skipped (disabled)."));
        }
    }

    private async Task<bool> HasPendingPostDownloadEnrichmentAsync(CancellationToken cancellationToken)
    {
        var pendingItems = await GetPendingPostDownloadItemsAsync(cancellationToken);
        return pendingItems.Count > 0;
    }

    private async Task RunScheduledRecentDownloadEnhancementIfDueAsync(CancellationToken cancellationToken)
    {
        if (await HasPendingPostDownloadEnrichmentAsync(cancellationToken))
        {
            _pipelineRequested = true;
            return;
        }

        if (ShouldDeferEnhancementForDownloadStagingAudio(cancellationToken))
        {
            return;
        }

        if (await HasActiveDownloadWorkAsync(cancellationToken))
        {
            return;
        }

        if (_enhancementStageRunning || _autoTagService.TryGetRunningEnhancementJobId(out _))
        {
            return;
        }

        var nowLocal = DateTimeOffset.Now;
        var profileContext = await BuildAutomationProfileContextAsync(cancellationToken);
        var folders = profileContext.FoldersById.Values
            .Where(IsEnhancementEligibleFolder)
            .ToList();
        if (folders.Count == 0)
        {
            return;
        }

        var state = await LoadRecentDownloadEnhancementStateAsync();
        var completedItems = await _queueRepository.GetCompletedTasksAsync(cancellationToken);
        var today = DateOnly.FromDateTime(nowLocal.DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var anyAttempted = false;

        foreach (var folder in folders)
        {
            var profile = ResolveAutomationProfileForFolder(
                profileContext,
                folder.Id.ToString(CultureInfo.InvariantCulture),
                folder.AutoTagProfileId);
            if (profile == null)
            {
                continue;
            }

            var settings = RecentDownloadEnhancementPolicy.ReadSettings(profile);
            if (!RecentDownloadEnhancementPolicy.IsEnabled(settings.Days))
            {
                continue;
            }

            var profileKey = string.IsNullOrWhiteSpace(profile.Id) ? folder.Id.ToString(CultureInfo.InvariantCulture) : profile.Id;
            if (state.LastCheckedLocalDateByProfileId.TryGetValue(profileKey, out var lastChecked)
                && string.Equals(lastChecked, today, StringComparison.Ordinal))
            {
                continue;
            }

            if (!RecentDownloadEnhancementPolicy.IsScheduleDue(settings.LocalTime, ParseLocalDate(lastChecked), nowLocal))
            {
                continue;
            }

            var dueItems = completedItems
                .Where(item => !state.ProcessedQueueUuids.Contains(item.QueueUuid)
                    && RecentDownloadEnhancementPolicy.IsDownloadDue(item.UpdatedAt, settings.Days, nowLocal))
                .ToList();
            var dueFiles = dueItems
                .SelectMany(DownloadQueueRepository.GetExistingMaterializedFilePaths)
                .Select(NormalizePathScope)
                .Where(path => IsPathUnderRoot(folder.RootPath, path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (dueFiles.Count == 0)
            {
                state.LastCheckedLocalDateByProfileId[profileKey] = today;
                await SaveRecentDownloadEnhancementStateAsync(state);
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    $"Automation: recent-download enhancement had no due files for {folder.RootPath}."));
                continue;
            }

            var ran = await RunRecentDownloadEnhancementJobAsync(
                folder,
                profile,
                dueFiles,
                cancellationToken);
            if (!ran)
            {
                continue;
            }

            anyAttempted = true;
            foreach (var item in dueItems)
            {
                state.ProcessedQueueUuids.Add(item.QueueUuid);
            }

            state.LastCheckedLocalDateByProfileId[profileKey] = today;
            await SaveRecentDownloadEnhancementStateAsync(state);
        }

        if (anyAttempted)
        {
            PruneRecentDownloadProcessedUuids(state, completedItems);
            await SaveRecentDownloadEnhancementStateAsync(state);
        }
    }

    private async Task<bool> RunRecentDownloadEnhancementJobAsync(
        FolderDto folder,
        TaggingProfile profile,
        IReadOnlyList<string> targetFiles,
        CancellationToken cancellationToken)
    {
        var profileConfigJson = _configBuilder.BuildConfigJson(profile);
        if (string.IsNullOrWhiteSpace(profileConfigJson))
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: recent-download enhancement skipped for {folder.RootPath} (profile config could not be built)."));
            return false;
        }

        var enhancementConfig = ClearEnrichmentTags(profileConfigJson);
        var enabledFeatures = GetEnabledRecentDownloadEnhancementFeatures(enhancementConfig);
        if (enabledFeatures.Count == 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: recent-download enhancement skipped for {folder.RootPath} (no Gap Filling tags or Sidecars actions)."));
            return true;
        }

        var featureConfig = BuildEnhancementFeatureConfig(
            enhancementConfig,
            enabledFeatures,
            folder.Id.ToString(CultureInfo.InvariantCulture),
            targetFiles);
        AutoTagJob? job = null;
        try
        {
            _taggingInProgress = true;
            job = await _autoTagService.StartJob(
                folder.RootPath,
                featureConfig,
                new AutoTagService.StartJobOptions(
                    Trigger: AutoTagLiterals.ScheduleTrigger,
                    ProfileId: profile.Id,
                    ProfileName: profile.Name,
                    RunIntent: AutoTagLiterals.RunIntentEnhancementRecentDownloads,
                    EnhancementFeature: enabledFeatures.Count == 1 ? enabledFeatures[0] : null,
                    SelectedEnhancementFeatures: EnhancementWorkflowSelection.OrderSelectedFeatures(enabledFeatures),
                    EnhancementGroupId: Guid.NewGuid().ToString("N")));
            if (job == null)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    $"Automation: recent-download enhancement skipped for {folder.RootPath} because downloads are active."));
                return false;
            }

            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: recent-download enhancement starting for {folder.RootPath} ({targetFiles.Count} file(s))."));
            MarkEnhancementStageStarted(job);
            await WaitForJobCompletionAsync(job, cancellationToken);
            MarkEnhancementStageFinished();
            var finished = _autoTagService.GetJob(job.Id) ?? job;
            var succeeded = string.Equals(finished.Status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                succeeded ? "info" : WarningLogLevel,
                $"Automation: recent-download enhancement {finished.Status} for {folder.RootPath}."));
            return succeeded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Recent-download enhancement failed for {RootPath}.", folder.RootPath);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                $"Automation: recent-download enhancement failed for {folder.RootPath} ({ex.Message})."));
            return false;
        }
        finally
        {
            MarkEnhancementStageFinished();
            _taggingInProgress = false;
        }
    }

    private static List<string> GetEnabledRecentDownloadEnhancementFeatures(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)
            || JsonNode.Parse(configJson) is not JsonObject root)
        {
            return new List<string>();
        }

        var features = new List<string>();
        if (root["gapFillTags"] is JsonArray gapFillTags && gapFillTags.Count > 0)
        {
            features.Add(AutoTagLiterals.EnhancementFeatureGapFill);
        }

        if (root[AutoTagLiterals.EnhancementStage] is JsonObject enhancementRoot
            && (EnhancementWorkflowSelection.HasSidecarLyricsActions(enhancementRoot)
                || EnhancementWorkflowSelection.HasExplicitCoverActions(enhancementRoot)))
        {
            features.Add(AutoTagLiterals.EnhancementFeatureSidecars);
        }

        return features;
    }

    private async Task<RecentDownloadEnhancementState> LoadRecentDownloadEnhancementStateAsync()
    {
        try
        {
            if (!File.Exists(_recentDownloadEnhancementStatePath))
            {
                return new RecentDownloadEnhancementState();
            }

            var json = await File.ReadAllTextAsync(_recentDownloadEnhancementStatePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new RecentDownloadEnhancementState();
            }

            var loaded = JsonSerializer.Deserialize<RecentDownloadEnhancementState>(json, ScheduleJsonOptions)
                ?? new RecentDownloadEnhancementState();
            loaded.LastCheckedLocalDateByProfileId ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            loaded.ProcessedQueueUuids ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load recent-download enhancement state.");
            return new RecentDownloadEnhancementState();
        }
    }

    private async Task SaveRecentDownloadEnhancementStateAsync(RecentDownloadEnhancementState state)
    {
        try
        {
            var json = JsonSerializer.Serialize(state, ScheduleJsonOptions);
            await File.WriteAllTextAsync(_recentDownloadEnhancementStatePath, json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to save recent-download enhancement state.");
        }
    }

    private static void PruneRecentDownloadProcessedUuids(
        RecentDownloadEnhancementState state,
        IReadOnlyList<DownloadQueueItem> completedItems)
    {
        var live = completedItems
            .Select(item => item.QueueUuid)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        state.ProcessedQueueUuids.RemoveWhere(uuid => !live.Contains(uuid));
    }

    private static DateOnly? ParseLocalDate(string? raw)
    {
        if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        return null;
    }

    private async Task RunScheduledEnhancementIfDueAsync(CancellationToken cancellationToken)
    {
        if (await HasPendingPostDownloadEnrichmentAsync(cancellationToken))
        {
            _pipelineRequested = true;
            return;
        }

        // Scheduled Shazam/AutoTag enhancement follows the same retry boundary as
        // post-download enrichment and recent-download enhancement. In particular,
        // a queued cooldown or a legacy retry-waiting row is unfinished download work.
        if (await HasActiveDownloadWorkAsync(cancellationToken))
        {
            return;
        }

        if (ShouldDeferEnhancementForDownloadStagingAudio(cancellationToken))
        {
            return;
        }

        if (await ShouldDeferEnhancementResumeForDownloadPipelineAsync(cancellationToken))
        {
            return;
        }

        var pausedWhileResuming = await ResumePausedEnhancementAsync(cancellationToken);
        if (pausedWhileResuming || _pipelineRequested)
        {
            return;
        }

        _ = await RunEnhancementStageAsync(
            forceRunEvenIfNotDue: false,
            sourceLabel: "schedule",
            quietWhenNoDue: true,
            cancellationToken: cancellationToken);
    }

    private async Task<bool> RunEnhancementStageAsync(
        bool forceRunEvenIfNotDue,
        string sourceLabel,
        bool quietWhenNoDue = false,
        IReadOnlyCollection<string>? restrictedFolderIds = null,
        CancellationToken cancellationToken = default)
    {
        var plan = await BuildEnhancementTargetPlanAsync(
            forceRunEvenIfNotDue,
            quietWhenNoDue,
            cancellationToken,
            restrictedFolderIds);
        if (plan is null)
        {
            return false;
        }

        var profileContext = await BuildAutomationProfileContextAsync(cancellationToken);
        var executionResult = await ExecuteEnhancementTargetsAsync(
            plan.DueTargets,
            profileContext,
            sourceLabel,
            cancellationToken);

        if (executionResult.AttemptedTargets.Count > 0)
        {
            await UpdateEnhancementScheduleStateAsync(executionResult.AttemptedTargets, DateTimeOffset.UtcNow);
        }

        return executionResult.PausedForEnrichment;
    }

    private async Task<EnhancementTargetPlan?> BuildEnhancementTargetPlanAsync(
        bool forceRunEvenIfNotDue,
        bool quietWhenNoDue,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? restrictedFolderIds = null)
    {
        var now = DateTimeOffset.UtcNow;
        var targets = await ResolveEnhancementTargetsAsync(now, cancellationToken);
        if (restrictedFolderIds != null && restrictedFolderIds.Count > 0)
        {
            var allowedFolderIds = restrictedFolderIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            targets = targets
                .Where(target => allowedFolderIds.Contains(target.FolderId))
                .ToList();
        }

        var dueTargets = targets.Where(target => target.IsDue).ToList();
        var skippedBySchedule = targets.Where(target => !target.IsDue).ToList();

        if (forceRunEvenIfNotDue && targets.Count > 0 && dueTargets.Count == 0)
        {
            dueTargets = targets.ToList();
            skippedBySchedule = new List<EnhancementTarget>();
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                "Automation: forcing enhancement resume for paused run (bypassing schedule delay)."));
        }

        if (!quietWhenNoDue)
        {
            LogSkippedEnhancementTargets(skippedBySchedule, now);
        }

        if (targets.Count == 0)
        {
            if (!quietWhenNoDue)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    "Automation: enhancement skipped (no AutoTag-enabled folders with schedules)."));
            }

            return null;
        }

        if (dueTargets.Count == 0)
        {
            if (!quietWhenNoDue)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    "Automation: enhancement skipped (no folders due by schedule)."));
            }

            return null;
        }

        return new EnhancementTargetPlan(targets, dueTargets);
    }

    private void LogSkippedEnhancementTargets(IEnumerable<EnhancementTarget> skippedTargets, DateTimeOffset now)
    {
        foreach (var skipped in skippedTargets)
        {
            var wait = skipped.ScheduleInterval.HasValue && skipped.LastRunAtUtc.HasValue
                ? skipped.ScheduleInterval.Value - (now - skipped.LastRunAtUtc.Value)
                : TimeSpan.Zero;
            var waitSuffix = wait > TimeSpan.Zero
                ? $" next due in {(int)Math.Ceiling(wait.TotalDays)} day(s)"
                : string.Empty;
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: enhancement skipped for {skipped.RootPath} (schedule not due).{waitSuffix}"));
        }
    }

    private async Task<EnhancementExecutionResult> ExecuteEnhancementTargetsAsync(
        IEnumerable<EnhancementTarget> dueTargets,
        AutomationProfileContext profileContext,
        string sourceLabel,
        CancellationToken cancellationToken)
    {
        var attemptedTargets = new List<EnhancementTarget>();
        foreach (var target in dueTargets)
        {
            var runResult = await RunEnhancementTargetAsync(
                target,
                profileContext,
                sourceLabel,
                cancellationToken);
            if (runResult.Attempted)
            {
                attemptedTargets.Add(target);
            }

            if (runResult.PausedForEnrichment)
            {
                return new EnhancementExecutionResult(attemptedTargets, true);
            }
        }

        return new EnhancementExecutionResult(attemptedTargets, false);
    }

    private async Task<EnhancementTargetRunResult> RunEnhancementTargetAsync(
        EnhancementTarget target,
        AutomationProfileContext profileContext,
        string sourceLabel,
        CancellationToken cancellationToken)
    {
        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: enhancement ({sourceLabel}) starting for {target.RootPath}."));

        AutoTagJob? enhancementJob = null;
        var attemptedJobs = new List<AutoTagJob>();
        try
        {
            _taggingInProgress = true;
            var enhancementProfile = ResolveAutomationProfileForFolder(
                profileContext,
                target.FolderId,
                target.FolderProfileReference);
            if (enhancementProfile == null)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    WarningLogLevel,
                    $"Automation: enhancement skipped for {target.RootPath} (folder has no valid current AutoTag profile)."));
                return new EnhancementTargetRunResult(false, false);
            }

            var profileConfigJson = _configBuilder.BuildConfigJson(enhancementProfile);
            if (string.IsNullOrWhiteSpace(profileConfigJson))
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    WarningLogLevel,
                    $"Automation: enhancement skipped for {target.RootPath} (folder profile config could not be built)."));
                return new EnhancementTargetRunResult(false, false);
            }

            var enhancementConfig = ClearEnrichmentTags(profileConfigJson);
            var enabledFeatures = GetEnabledEnhancementFeatures(enhancementConfig);
            if (enabledFeatures.Count == 0)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    $"Automation: enhancement skipped for {target.RootPath} (profile has no gap-fill tags or enhancement workflows)."));
                return new EnhancementTargetRunResult(true, false);
            }

            var enhancementGroupId = Guid.NewGuid().ToString("N");
            var featureSummary = string.Join(", ", enabledFeatures);
            cancellationToken.ThrowIfCancellationRequested();
            var featureConfig = BuildEnhancementFeatureConfig(enhancementConfig, enabledFeatures, target.FolderId);
            enhancementJob = await _autoTagService.StartJob(
                target.RootPath,
                featureConfig,
                new AutoTagService.StartJobOptions(
                    Trigger: AutoTagLiterals.ScheduleTrigger,
                    ProfileId: enhancementProfile.Id,
                    ProfileName: enhancementProfile.Name,
                    RunIntent: AutoTagLiterals.RunIntentEnhancementOnly,
                    EnhancementFeature: enabledFeatures.Count == 1 ? enabledFeatures[0] : null,
                    SelectedEnhancementFeatures: EnhancementWorkflowSelection.OrderSelectedFeatures(enabledFeatures),
                    EnhancementGroupId: enhancementGroupId));
            if (enhancementJob == null)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    "info",
                    $"Automation: enhancement sections {featureSummary} skipped for {target.RootPath} because downloads are active."));
                return new EnhancementTargetRunResult(attemptedJobs.Count > 0, false);
            }

            attemptedJobs.Add(enhancementJob);
            MarkEnhancementStageStarted(enhancementJob);
            await WaitForJobCompletionAsync(enhancementJob, cancellationToken);
            MarkEnhancementStageFinished();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Automation enhancement failed for target {RootPath}.", target.RootPath);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                ErrorLogLevel,
                $"Automation: enhancement failed for {target.RootPath} ({ex.Message})."));
            return new EnhancementTargetRunResult(true, false);
        }
        finally
        {
            MarkEnhancementStageFinished();
            _taggingInProgress = false;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: enhancement ({sourceLabel}) finished for {target.RootPath} "
            + $"({attemptedJobs.Count} section job(s), last status={enhancementJob?.Status ?? "skipped"})."));

        // Single decision point after the pause: TryPauseEnhancementAsync already queued the
        // resume folders (QueueResumeFoldersForPausedEnhancementJob), so this block only logs
        // the outcome and reports PausedForEnrichment upstream — never double-queues.
        if (enhancementJob != null
            && (string.Equals(enhancementJob.Status, AutoTagLiterals.CanceledStatus, StringComparison.OrdinalIgnoreCase)
                || string.Equals(enhancementJob.Status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase)
                || string.Equals(enhancementJob.Status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase))
            && _enhancementPauseRequested)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: enhancement paused to prioritize pending post-download enrichment ({target.RootPath})."));
            return new EnhancementTargetRunResult(false, true);
        }

        var attempted = attemptedJobs.Any(job =>
            !string.Equals(job.Status, AutoTagLiterals.CanceledStatus, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(job.Status, AutoTagLiterals.InterruptedStatus, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(job.Status, AutoTagLiterals.PausedStatus, StringComparison.OrdinalIgnoreCase));
        return new EnhancementTargetRunResult(attempted, false);
    }

    private void MarkEnhancementStageStarted(AutoTagJob? job)
    {
        _enhancementPauseRequested = false;
        _enhancementStageRunning = true;
        _activeEnhancementJobId = job?.Id;
        SetPhase(OrchestrationPhase.EnhancementRunning);
    }

    private void MarkEnhancementStageFinished()
    {
        _enhancementStageRunning = false;
        _activeEnhancementJobId = null;
        if (_enhancementResumeAwaitingPipelineCompletion)
        {
            SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
        }
    }

    private async Task<bool> TryPauseEnhancementForPendingPipelineAsync(CancellationToken cancellationToken)
    {
        string? runningEnhancementJobId = null;
        if (!_enhancementStageRunning && !_autoTagService.TryGetRunningEnhancementJobId(out runningEnhancementJobId))
        {
            return false;
        }

        return await TryPauseEnhancementAsync(
            new EnhancementPauseRequest(
                runningEnhancementJobId,
                EnhancementPauseReason.PendingPipeline,
                "Automation: enhancement pause requested to prioritize pending post-download enrichment."),
            cancellationToken);
    }

    private async Task<bool> TryPauseEnhancementAsync(
        EnhancementPauseRequest request,
        CancellationToken cancellationToken)
    {
        if (_enhancementPauseRequested)
        {
            return true;
        }

        await _enhancementPauseLock.WaitAsync(cancellationToken);
        try
        {
            if (_enhancementPauseRequested)
            {
                return true;
            }

            var jobId = _activeEnhancementJobId;
            if (string.IsNullOrWhiteSpace(jobId))
            {
                jobId = request.FallbackJobId;
            }

            if (string.IsNullOrWhiteSpace(jobId))
            {
                return false;
            }

            var runningJob = _autoTagService.GetJob(jobId);
            if (!ShouldPauseEnhancementJobForEnrichment(runningJob, request.Reason))
            {
                return false;
            }

            _enhancementPauseRequested = true;
            _enhancementResumeAwaitingPipelineCompletion = true;
            _pipelineRequested = true;
            _queueIdleSince = null;
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                request.ConfigLogMessage));

            var stopped = await _autoTagService.StopJobAsync(jobId, "automation");
            if (stopped)
            {
                if (request.Reason == EnhancementPauseReason.PendingPipeline)
                {
                    _enhancementInterruptedByEnrichment = true;
                    SaveOrchestrationRuntimeState();
                }

                QueueResumeFoldersForPausedEnhancementJob(jobId);
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    LogEnhancementPauseSuccess(jobId);
                }
                return true;
            }

            _enhancementPauseRequested = false;
            _enhancementResumeAwaitingPipelineCompletion = false;
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogEnhancementPauseAlreadyStopped(jobId);
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEnhancementPauseFailure(ex);
            return false;
        }
        finally
        {
            _enhancementPauseLock.Release();
        }
    }

    private void LogEnhancementPauseSuccess(string jobId)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "Automation enhancement job {JobId} paused to prioritize pending post-download enrichment.",
            jobId);
    }

    private void LogEnhancementPauseAlreadyStopped(string jobId)
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation(
            "Automation enhancement job {JobId} could not be paused while prioritizing pending post-download enrichment.",
            jobId);
    }

    private void LogEnhancementPauseFailure(Exception exception)
    {
        _logger.LogWarning(exception, "Failed to pause enhancement for pending post-download enrichment.");
    }

    private bool HasPendingEnhancementResumeFolders()
    {
        lock (_enhancementResumeLock)
        {
            return _pendingEnhancementResumeFolderIds.Count > 0
                   || _pendingEnhancementResumeRootPaths.Count > 0;
        }
    }

    private async Task<bool> ShouldDeferEnhancementResumeForDownloadPipelineAsync(CancellationToken cancellationToken)
    {
        if (!_enhancementResumeAwaitingPipelineCompletion)
        {
            return false;
        }

        if (await _queueRepository.HasRunnableDownloadsAsync(cancellationToken))
        {
            SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
            return true;
        }

        if (_autoTagService.HasRunningJobs())
        {
            SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
            return true;
        }

        if (await HasPendingPostDownloadEnrichmentAsync(cancellationToken))
        {
            _pipelineRequested = true;
            SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
            return true;
        }

        if (_pipelineRequested)
        {
            SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
            return true;
        }

        if (_enhancementResumeNotBeforeUtc.HasValue && DateTimeOffset.UtcNow < _enhancementResumeNotBeforeUtc.Value)
        {
            SetPhase(OrchestrationPhase.EnhancementResumeCooldown, _enhancementResumeNotBeforeUtc);
            return true;
        }

        if (!HasPendingEnhancementResumeFolders())
        {
            _enhancementResumeAwaitingPipelineCompletion = false;
            _enhancementInterruptedByEnrichment = false;
            _enhancementResumeNotBeforeUtc = null;
            SaveOrchestrationRuntimeState();
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            "Automation: download pipeline settled; enhancement resume unlocked."));
        return false;
    }

    private void QueueResumeFoldersForPausedEnhancementJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return;
        }

        var job = _autoTagService.GetJob(jobId);
        if (job == null)
        {
            return;
        }

        // Symmetry rule: every intent that pause-for-pipeline may stop must be resumable.
        // download_enrichment runs are managed by their own pipeline; manual_enrichment is
        // resumed explicitly by the user via POST /jobs/{id}/resume.
        if (string.Equals(job.RunIntent, AutoTagLiterals.RunIntentDownloadEnrichment, StringComparison.OrdinalIgnoreCase)
            || string.Equals(job.RunIntent, AutoTagLiterals.RunIntentManualEnrichment, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(job.RootPath))
        {
            return;
        }

        QueueEnhancementResumeRootPath(job.RootPath);
    }

    private static bool PathScopesOverlap(string candidateScope, string comparisonScope)
    {
        if (string.IsNullOrWhiteSpace(candidateScope) || string.IsNullOrWhiteSpace(comparisonScope))
        {
            return false;
        }

        var normalizedCandidate = NormalizePathScope(candidateScope);
        var normalizedComparison = NormalizePathScope(comparisonScope);
        if (string.IsNullOrWhiteSpace(normalizedCandidate) || string.IsNullOrWhiteSpace(normalizedComparison))
        {
            return false;
        }

        return IsPathWithinScope(normalizedCandidate, normalizedComparison)
               || IsPathWithinScope(normalizedComparison, normalizedCandidate);
    }

    private static bool IsPathWithinScope(string candidatePath, string scopePath)
    {
        if (string.Equals(candidatePath, scopePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var scopeWithSeparator = EnsureTrailingDirectorySeparator(scopePath);
        return candidatePath.StartsWith(scopeWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePathScope(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static string EnsureTrailingDirectorySeparator(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.EndsWith(Path.DirectorySeparatorChar)
            || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private string? GetAutoTagConfigJson(TaggingProfile? profile)
        => profile is null
            ? null
            : _configBuilder.BuildConfigJson(profile);

    private List<PipelineWorkGroup> BuildPipelineWorkGroups(
        AutomationProfileContext profileContext,
        IReadOnlyList<DownloadQueueItem> pendingItems,
        string downloadRootPath)
    {
        var groups = new List<PipelineWorkGroup>();
        var soulseekRecoveryItems = new List<DownloadQueueItem>();
        var soulseekPendingItems = new List<DownloadQueueItem>();
        foreach (var destinationGroup in pendingItems
                     .Where(item => item.DestinationFolderId.HasValue)
                     .GroupBy(item => item.DestinationFolderId!.Value)
                     .OrderBy(group => group.Key))
        {
            var destinationFolderId = destinationGroup.Key;
            var folderProfileReference = profileContext.FoldersById.TryGetValue(destinationFolderId, out var folder)
                ? folder.AutoTagProfileId
                : null;
            var profile = ResolveAutomationProfileForFolder(
                profileContext,
                destinationFolderId.ToString(CultureInfo.InvariantCulture),
                folderProfileReference);
            if (profile == null)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    WarningLogLevel,
                    $"Automation: completed downloads skipped for destination folder {destinationFolderId} (folder has no valid current AutoTag profile)."));
                continue;
            }

            var configJson = GetAutoTagConfigJson(profile);
            if (string.IsNullOrWhiteSpace(configJson))
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    WarningLogLevel,
                    $"Automation: completed downloads skipped for destination folder {destinationFolderId} (profile config could not be built)."));
                continue;
            }

            var items = destinationGroup
                .OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.Id)
                .ToList();
            // Partition by the engine that actually delivered the file. SourceService records how the
            // download was requested, which is not the same thing: a Soulseek download reached through
            // another engine's fallback still arrives from a peer and needs the peer operation.
            var soulseekItems = items.Where(IsSoulseekCompletedItem).ToList();
            var ordinaryItems = items.Where(item => !IsSoulseekCompletedItem(item)).ToList();

            var recoveryItems = ordinaryItems
                .Where(IsFinalizationRecoveryItem)
                .ToList();
            AddPipelineWorkGroup(
                groups,
                destinationFolderId,
                profile,
                configJson,
                recoveryItems,
                ResolveRecordedSourceAudioFilesUnderRoot(recoveryItems, downloadRootPath),
                downloadRootPath);

            var recoveryQueueUuids = recoveryItems
                .Select(item => item.QueueUuid)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var itemsWithSourceFiles = ordinaryItems
                .Where(item => !recoveryQueueUuids.Contains(item.QueueUuid))
                .Where(item => HasExistingSourceUnderRoot(item, downloadRootPath))
                .ToList();
            AddPipelineWorkGroup(
                groups,
                destinationFolderId,
                profile,
                configJson,
                itemsWithSourceFiles,
                ResolveExistingSourceAudioFilesUnderRoot(itemsWithSourceFiles, downloadRootPath),
                downloadRootPath);

            if (recoveryItems.Count == 0 && itemsWithSourceFiles.Count == 0 && soulseekItems.Count == 0)
            {
                _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                    DateTimeOffset.UtcNow,
                    WarningLogLevel,
                    $"Automation: completed downloads skipped for destination folder {destinationFolderId} (no candidate source audio files remain under download staging)."));
            }

            // Collected here and appended only after every ordinary group, so destination-folder processing
            // always finishes before any peer operation starts. A Soulseek album and a catalogue download
            // landing in the same folder must not be enriched as one operation: one needs its identity
            // resolved from the file, the other already carries it.
            soulseekRecoveryItems.AddRange(soulseekItems.Where(IsFinalizationRecoveryItem));
            soulseekPendingItems.AddRange(soulseekItems.Where(item => !IsFinalizationRecoveryItem(item)));
        }

        AddSoulseekEnrichmentGroups(groups, profileContext, soulseekRecoveryItems, soulseekPendingItems, downloadRootPath);

        if (groups.Count > 1)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: split completed downloads into {groups.Count} destination/profile group(s)."));
        }

        return groups;
    }

    /// <summary>
    ///     Whether a completed download's audio actually came from Soulseek.
    /// </summary>
    /// <remarks>
    ///     Read from the engine that delivered the file, never from <c>SourceService</c> and never from how
    ///     the reader initiated it. A request routed through another engine's fallback is still a peer file,
    ///     and giving it the catalogue operation would tag it with whatever the peer embedded instead of
    ///     resolving its identity.
    /// </remarks>
    private static bool IsSoulseekCompletedItem(DownloadQueueItem item)
        => string.Equals(item.Engine, SoulseekQueueItem.EngineId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Appends the Soulseek enrichment groups, after every ordinary group.
    /// </summary>
    /// <remarks>
    ///     Scoped by destination profile and release preference, and targeting only queue-owned paths under
    ///     the download root. Never fed to <c>download_enrichment</c> and never offered to the manual
    ///     endpoint's unowned-audio scan: those files belong to the queue until this operation finishes with
    ///     them.
    /// </remarks>
    private void AddSoulseekEnrichmentGroups(
        List<PipelineWorkGroup> groups,
        AutomationProfileContext profileContext,
        List<DownloadQueueItem> soulseekRecoveryItems,
        List<DownloadQueueItem> soulseekPendingItems,
        string downloadRootPath)
    {
        AddSoulseekGroup(groups, profileContext, soulseekRecoveryItems, downloadRootPath, recovery: true);
        AddSoulseekGroup(groups, profileContext, soulseekPendingItems, downloadRootPath, recovery: false);

        var added = groups.Count(group =>
            string.Equals(group.RunIntent, AutoTagLiterals.RunIntentSoulseekEnrichment, StringComparison.OrdinalIgnoreCase));
        if (added > 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: Soulseek enrichment queued for {added} group(s) after ordinary destination-folder processing."));
        }
    }

    /// <summary>
    ///     Marks a run config as the shared external-file enrichment operation.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Both halves of this are what make the runner recognise the job as an external-file operation,
    ///         and without them the operation does not function at all rather than merely degrading:
    ///         the album-organization boundary is skipped, and the staged sidecar pass has no destination to
    ///         write beside.
    ///     </para>
    ///     <para>
    ///         The destination folder and the release mode are both already decided by the partition that
    ///         produced this group: the folder is a fact from the queue, and the mode was resolved from the
    ///         item's recorded category or the reader's saved preference, never guessed here.
    ///     </para>
    /// </remarks>
    private static string ApplySoulseekOperationShape(string configJson, long destinationFolderId, string mode, string destinationRoot)
    {
        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject root)
            {
                return configJson;
            }

            if (destinationFolderId is > 0)
            {
                root["manualDestinationFolderId"] = destinationFolderId;
            }

            root[AutoTagLiterals.ManualReleasePreferenceKey] = mode;
            root["moveSuccess"] = true;
            root["moveSuccessPath"] = Path.GetFullPath(destinationRoot);
            root["moveFailed"] = false;
            root.Remove("moveFailedPath");

            // Stated explicitly rather than left to the enrichment stage plan. Both are already set by the
            // manual stage builder, and spelling them out here means this operation cannot silently lose
            // album organization if that builder's behaviour changes.
            root["materializeToTemplatePath"] = true;
            root["organizeSidecarsIntoTemplateFolders"] = true;

            // Same enrichment path as every other run. The only distinction is that Shazam must
            // fingerprint; it must not be skipped because the peer file already has a title and artist.
            root[AutoTagLiterals.ManualForceFingerprintKey] = true;
            EnsureSoulseekFingerprintPlatform(root);

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return configJson;
        }
    }

    private static void EnsureSoulseekFingerprintPlatform(JsonObject root)
    {
        if (root[AutoTagLiterals.PlatformsKey] is not JsonArray platforms)
        {
            platforms = new JsonArray();
            root[AutoTagLiterals.PlatformsKey] = platforms;
        }

        if (platforms.Any(value => string.Equals(value?.GetValue<string>(), "shazam", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        platforms.Add("shazam");
    }

    /// <summary>The release mode that means "organise this as an album".</summary>
    internal const string SoulseekAlbumMode = "album";

    /// <summary>The release mode that means "organise this as a single".</summary>
    internal const string SoulseekSingleMode = "single";

    /// <summary>Uses the saved release-selection preference, or recorded category when no choice was saved.</summary>
    internal static string? ResolveEffectiveSoulseekMode(string? recordedCategory, string? savedProfilePreference)
    {
        // This is a selection preference, not a declaration of the audio's release type.
        // The shared runner keeps the actual verified release when the preferred alternative does not exist.
        if (IsValidSoulseekMode(savedProfilePreference))
            return savedProfilePreference!.Trim().ToLowerInvariant();
        return IsValidSoulseekMode(recordedCategory)
            ? recordedCategory!.Trim().ToLowerInvariant() : null;
    }

    private static bool IsValidSoulseekMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim();
        return string.Equals(normalized, SoulseekAlbumMode, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, SoulseekSingleMode, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The manual-enrichment release preference the reader saved, read off a built profile config.
    /// </summary>
    /// <remarks>
    ///     Read from the built config rather than from a profile property, because there is no such property:
    ///     the AutoTag page keeps this choice in its runtime config, the profile snapshot carries it in
    ///     <c>AutoTagSettings.Data</c> as extension data, and <c>AutoTagConfigBuilder</c> copies that data onto
    ///     the built config. Reading the built config is therefore reading exactly what the reader saved.
    /// </remarks>
    internal static string? ReadSavedProfileReleasePreference(string builtProfileConfigJson)
    {
        if (string.IsNullOrWhiteSpace(builtProfileConfigJson))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(builtProfileConfigJson) is not JsonObject root)
            {
                return null;
            }

            return root.TryGetPropertyValue(AutoTagLiterals.ManualReleasePreferenceKey, out var node)
                && node is JsonValue value
                && value.TryGetValue<string>(out var preference)
                    ? preference
                    : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    ///     One Soulseek run's worth of work: a single destination and a single effective release mode.
    /// </summary>
    internal sealed record SoulseekRunPartition(long DestinationFolderId, string Mode, IReadOnlyList<DownloadQueueItem> Items);

    /// <summary>
    ///     Splits queued Soulseek downloads into the runs they actually need.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Grouped by destination and by each item's own effective mode. Neither key is optional: two
    ///         destination folders cannot share a run. Files sharing a saved preference can share a run
    ///         while retaining different actual release types.
    ///     </para>
    ///     <para>
    ///         Each item's mode uses the saved destination preference first and its own category only
    ///         when no preference exists. Items whose mode cannot be resolved are left out rather than folded into a
    ///         run: they stay untouched in the queue, which keeps them recoverable and still eligible for a
    ///         later pass once the missing choice exists. No new queue state is introduced for that - an item
    ///         simply is not part of any run this pass.
    ///     </para>
    /// </remarks>
    internal static IReadOnlyList<SoulseekRunPartition> PartitionSoulseekRuns(
        IReadOnlyList<DownloadQueueItem> soulseekItems,
        Func<long, string?> savedPreferenceForFolder)
    {
        var resolved = new List<(long FolderId, string Mode, DownloadQueueItem Item)>();
        foreach (var item in soulseekItems)
        {
            var folderId = item.DestinationFolderId;
            if (folderId is not > 0)
            {
                continue;
            }

            var mode = ResolveEffectiveSoulseekMode(
                ReadSoulseekReleaseCategory(item),
                savedPreferenceForFolder(folderId.Value));
            if (mode is not null)
            {
                resolved.Add((folderId.Value, mode, item));
            }
        }

        return resolved
            .GroupBy(entry => (entry.FolderId, entry.Mode))
            .Select(group => new SoulseekRunPartition(
                group.Key.FolderId,
                group.Key.Mode,
                [.. group.Select(entry => entry.Item)]))
            .OrderBy(partition => partition.DestinationFolderId)
            .ThenBy(partition => partition.Mode, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     Queued Soulseek downloads whose release mode neither source can supply.
    /// </summary>
    internal static IReadOnlyList<DownloadQueueItem> SoulseekItemsWithoutMode(
        IReadOnlyList<DownloadQueueItem> soulseekItems,
        Func<long, string?> savedPreferenceForFolder)
        => [.. soulseekItems.Where(item =>
            item.DestinationFolderId is > 0
            && ResolveEffectiveSoulseekMode(
                ReadSoulseekReleaseCategory(item),
                savedPreferenceForFolder(item.DestinationFolderId!.Value)) is null)];

    private void AddSoulseekGroup(
        List<PipelineWorkGroup> groups,
        AutomationProfileContext profileContext,
        List<DownloadQueueItem> soulseekItems,
        string downloadRootPath,
        bool recovery)
    {
        if (soulseekItems.Count == 0)
        {
            return;
        }

        // The reader's saved choice, read off the built config for each destination's profile. Resolving the
        // profile once per folder rather than per item, because building a profile config is not free and the
        // same folder's answer is the same for every item in it.
        var savedPreferenceCache = new Dictionary<long, string?>();

        string? SavedPreferenceFor(long folderId)
        {
            if (savedPreferenceCache.TryGetValue(folderId, out var cached))
            {
                return cached;
            }

            var resolved = ReadSavedProfileReleasePreference(BuildProfileConfigForFolder(profileContext, folderId) ?? string.Empty);
            savedPreferenceCache[folderId] = resolved;
            return resolved;
        }

        // Every item that cannot be told which mode it is stays out of every run. No invented mode, and no
        // new queue state: an item in no run is untouched, still recoverable, and still picked up next pass.
        var unresolved = SoulseekItemsWithoutMode(soulseekItems, SavedPreferenceFor);
        if (unresolved.Count > 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: {unresolved.Count} Soulseek download(s) left pending because neither the peer's folder "
                + "contents nor a saved manual-enrichment release preference could say whether they are an album "
                + "or a single. Set the manual enrichment release type on the destination folder's AutoTag profile; "
                + "the verified audio is on disk and will be enriched once a choice exists."));
        }

        foreach (var partition in PartitionSoulseekRuns(soulseekItems, SavedPreferenceFor))
        {
            AddSoulseekPartitionGroup(groups, profileContext, partition, downloadRootPath, recovery);
        }
    }

    private void AddSoulseekPartitionGroup(
        List<PipelineWorkGroup> groups,
        AutomationProfileContext profileContext,
        SoulseekRunPartition partition,
        string downloadRootPath,
        bool recovery)
    {
        var destinationFolderId = partition.DestinationFolderId;
        var profile = ResolveAutomationProfileForFolder(
            profileContext,
            destinationFolderId.ToString(CultureInfo.InvariantCulture),
            profileContext.FoldersById.TryGetValue(destinationFolderId, out var folder)
                ? folder.AutoTagProfileId
                : null);
        if (profile is null)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: Soulseek enrichment skipped for destination folder {destinationFolderId} (folder has no valid current AutoTag profile)."));
            return;
        }

        var configJson = GetAutoTagConfigJson(profile);
        if (string.IsNullOrWhiteSpace(configJson))
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: Soulseek enrichment skipped for destination folder {destinationFolderId} (profile config could not be built)."));
            return;
        }

        if (folder is null || string.IsNullOrWhiteSpace(folder.RootPath))
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: Soulseek enrichment skipped for destination folder {destinationFolderId} (destination path is missing)."));
            return;
        }

        configJson = ApplySoulseekOperationShape(configJson, destinationFolderId, partition.Mode, folder.RootPath);

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            DateTimeOffset.UtcNow,
            "info",
            $"Automation: Soulseek enrichment for destination folder {destinationFolderId} prefers "
            + $"'{partition.Mode}', covering {partition.Items.Count} download(s); verified release availability decides each file's actual release."));

        var sourceFiles = recovery
            ? ResolveRecordedSourceAudioFilesUnderRoot(partition.Items, downloadRootPath)
            : ResolveExistingSourceAudioFilesUnderRoot(
                partition.Items.Where(item => HasExistingSourceUnderRoot(item, downloadRootPath)).ToList(),
                downloadRootPath);

        AddPipelineWorkGroup(
            groups,
            destinationFolderId,
            profile,
            configJson,
            partition.Items,
            sourceFiles,
            downloadRootPath,
            AutoTagLiterals.RunIntentSoulseekEnrichment);
    }

    private string? BuildProfileConfigForFolder(AutomationProfileContext profileContext, long folderId)
    {
        var profile = ResolveAutomationProfileForFolder(
            profileContext,
            folderId.ToString(CultureInfo.InvariantCulture),
            profileContext.FoldersById.TryGetValue(folderId, out var folder)
                ? folder.AutoTagProfileId
                : null);

        return profile is null ? null : GetAutoTagConfigJson(profile);
    }

    /// <summary>
    ///     The release category recorded on a queued item's payload, or null when the folder gave no evidence.
    /// </summary>
    private static string? ReadSoulseekReleaseCategory(DownloadQueueItem item)
    {
        if (string.IsNullOrWhiteSpace(item.PayloadJson))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(item.PayloadJson) is not JsonObject payload)
            {
                return null;
            }

            foreach (var category in new[] { "SoulseekReleaseCategory", "soulseekReleaseCategory" }
                .Select(key => payload.TryGetPropertyValue(key, out var node)
                    && node is JsonValue value
                    && value.TryGetValue<string>(out var category)
                    ? category
                    : null)
                .Where(category => !string.IsNullOrWhiteSpace(category)))
            {
                return category!.Trim();
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static void AddPipelineWorkGroup(
        List<PipelineWorkGroup> groups,
        long destinationFolderId,
        TaggingProfile profile,
        string configJson,
        IReadOnlyList<DownloadQueueItem> items,
        List<string> sourceFiles,
        string downloadRootPath,
        string runIntent = AutoTagLiterals.RunIntentDownloadEnrichment)
    {
        if (items.Count == 0 || sourceFiles.Count == 0)
        {
            return;
        }

        var scopedConfigJson = ApplyTargetFiles(configJson, sourceFiles);
        scopedConfigJson = AddQueuedReleaseNumbering(scopedConfigJson, items, sourceFiles, downloadRootPath);
        groups.Add(new PipelineWorkGroup(
            destinationFolderId,
            profile,
            scopedConfigJson,
            GetAutoTagStages(scopedConfigJson),
            items,
            items
                .Select(item => item.QueueUuid)
                .Where(queueUuid => !string.IsNullOrWhiteSpace(queueUuid))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            sourceFiles,
            BuildCompletionMarkers(items),
            runIntent));
    }

    internal static string AddQueuedReleaseNumbering(
        string configJson, IReadOnlyList<DownloadQueueItem> items, IReadOnlyCollection<string> sourceFiles, string stagingRoot)
    {
        if (JsonNode.Parse(configJson) is not JsonObject config) return configJson;
        var targets = sourceFiles.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var numbers = new Dictionary<string, LocalAutoTagRunner.QueuedReleaseNumbering?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var payload = QueuePreResolutionPayload.ParseOrEmpty(item.PayloadJson);
            int ReadNumber(string field, string? alias = null)
            {
                var value = payload[field] ?? payload[char.ToLowerInvariant(field[0]) + field[1..]];
                var number = int.TryParse(value?.ToString(), out var parsed) ? parsed : 0;
                return number > 0 ? number : alias is null ? 0 : ReadNumber(alias);
            }
            string? ReadText(string field) =>
                (payload[field] ?? payload[char.ToLowerInvariant(field[0]) + field[1..]])?.ToString();

            var compilation = bool.TryParse(ReadText("AppliedPlaylistCompilation"), out var applied) && applied;
            var track = compilation ? ReadNumber("Position") : ReadNumber("TrackNumber", "SpotifyTrackNumber");
            var numbering = track > 0
                ? new LocalAutoTagRunner.QueuedReleaseNumbering(
                    compilation ? ReadText("CollectionName") : ReadText("Album"),
                    compilation ? "Various Artists" : ReadText("AlbumArtist"),
                    compilation ? null : ReadText("Barcode"),
                    track, compilation ? 0 : ReadNumber("TrackTotal", "SpotifyTotalTracks"),
                    compilation ? 1 : ReadNumber("DiscNumber", "SpotifyDiscNumber"), ReadNumber("DiscTotal"))
                : null;
            foreach (var path in DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(item, stagingRoot, requireExisting: false))
            {
                if (targets.Contains(path) && !numbers.TryAdd(path, numbering)) numbers[path] = null;
            }
        }

        config["queuedReleaseNumbering"] = JsonSerializer.SerializeToNode(
            numbers.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value),
            ScheduleJsonOptions);
        return config.ToJsonString(ScheduleJsonOptions);
    }

    private static AutoTagStages GetAutoTagStages(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return new AutoTagStages(false, false);
        }

        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject root)
            {
                return new AutoTagStages(false, false);
            }

            var enrichmentCount = ReadArrayCount(root, "tags");
            var enhancementCount = ReadArrayCount(root, "gapFillTags");
            return new AutoTagStages(enrichmentCount > 0, enhancementCount > 0 || EnhancementWorkflowSelection.HasConfiguredEnhancementWorkflows(root));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AutoTagStages(false, false);
        }
    }

    private static List<string> GetEnabledEnhancementFeatures(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)
            || JsonNode.Parse(configJson) is not JsonObject root)
        {
            return new List<string>();
        }

        var features = new List<string>();
        if (EnhancementWorkflowSelection.IsGapFillRunnable(root))
        {
            features.Add(AutoTagLiterals.EnhancementFeatureGapFill);
        }

        if (root[AutoTagLiterals.EnhancementStage] is not JsonObject enhancementRoot)
        {
            return features;
        }

        if (EnhancementWorkflowSelection.IsSidecarsRunnable(enhancementRoot))
        {
            features.Add(AutoTagLiterals.EnhancementFeatureSidecars);
        }
        // Quality Checks is deliberately not collected here. It is manual-only — it never joins a
        // scheduled enhancement — so a stored profile that still carries the legacy
        // "qualityChecks.enabled" flag must not schedule it. It runs from its own section action,
        // which is driven by EnhancementWorkflowSelection.HasConfiguredQualityChecks.
        if (EnhancementWorkflowSelection.IsFolderUniformityRunnable(enhancementRoot))
        {
            features.Add(AutoTagLiterals.EnhancementFeatureFolderUniformity);
        }

        return features;
    }

    private static string BuildEnhancementFeatureConfig(
        string configJson,
        IReadOnlyCollection<string> selectedFeatures,
        string folderId,
        IReadOnlyList<string>? targetFiles = null)
    {
        if (JsonNode.Parse(configJson) is not JsonObject root)
        {
            throw new InvalidOperationException("Enhancement profile config is invalid.");
        }

        var selected = EnhancementWorkflowSelection.NormalizeSelectedFeatures(selectedFeatures);
        long.TryParse(folderId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericFolderId);
        if (numericFolderId > 0)
        {
            root["destinationFolderId"] = numericFolderId;
        }
        EnhancementWorkflowSelection.ApplyFeatureSelection(
            root,
            selected,
            numericFolderId > 0 ? [numericFolderId] : Array.Empty<long>(),
            targetFiles);

        return root.ToJsonString(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        });
    }

    private static string ClearEnhancementTags(string configJson)
    {
        return ClearStageTags(configJson, clearEnrichment: false, clearEnhancement: true);
    }

    private static string ClearEnrichmentTags(string configJson)
    {
        return ClearStageTags(configJson, clearEnrichment: true, clearEnhancement: false);
    }

    private static string ApplyTargetFiles(string configJson, List<string> targetFiles)
    {
        if (string.IsNullOrWhiteSpace(configJson) || targetFiles.Count == 0)
        {
            return configJson;
        }

        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject root)
            {
                return configJson;
            }

            var files = targetFiles
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                return configJson;
            }

            var targetFilesNode = new JsonArray();
            foreach (var path in files)
            {
                targetFilesNode.Add(path);
            }

            root[AutoTagLiterals.TargetFilesKey] = targetFilesNode;
            return root.ToJsonString(new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return configJson;
        }
    }

    private static string ClearStageTags(string configJson, bool clearEnrichment, bool clearEnhancement)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return configJson;
        }

        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject root)
            {
                return configJson;
            }

            if (clearEnrichment)
            {
                root["tags"] = new JsonArray();
            }

            if (clearEnhancement)
            {
                root["gapFillTags"] = new JsonArray();
            }

            return root.ToJsonString(new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return configJson;
        }
    }

    private static int ReadArrayCount(JsonObject root, string key)
    {
        return root[key] is JsonArray array ? array.Count : 0;
    }

    private async Task<AutomationProfileContext> BuildAutomationProfileContextAsync(CancellationToken cancellationToken)
    {
        var state = await _profileResolutionService.LoadNormalizedStateAsync(includeFolders: true, cancellationToken);
        return new AutomationProfileContext(state.Profiles, state.Defaults, state.DefaultProfile, state.FoldersById);
    }

    private static TaggingProfile? ResolveAutomationProfileForFolder(
        AutomationProfileContext context,
        string folderId,
        string? folderProfileReference)
    {
        if (long.TryParse(folderId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFolderId)
            && context.FoldersById.TryGetValue(parsedFolderId, out var folder))
        {
            var normalizedFolderProfile = ResolveProfileReference(context.Profiles, folder.AutoTagProfileId);
            if (normalizedFolderProfile != null)
            {
                return normalizedFolderProfile;
            }
        }

        if (!string.IsNullOrWhiteSpace(folderProfileReference))
        {
            var assignedProfile = ResolveProfileReference(context.Profiles, folderProfileReference);
            if (assignedProfile != null)
            {
                return assignedProfile;
            }
        }

        return null;
    }

    private async Task<List<DownloadQueueItem>> GetPendingPostDownloadItemsAsync(
        CancellationToken cancellationToken,
        IReadOnlyDictionary<long, FolderDto>? foldersById = null)
    {
        EnsureProcessedCompletionStateLoaded();
        var queueItems = await _queueRepository.GetTasksAsync(cancellationToken: cancellationToken);
        var completedItems = await RecoverMissingDestinationFoldersAsync(
            queueItems
                .Where(item => string.Equals(item.Status, AutoTagLiterals.CompletedStatus, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.Id)
                .ToList(),
            cancellationToken);
        LogCompletedDownloadEligibilityDiagnostics(completedItems, foldersById);
        completedItems = completedItems
            .Where(item => item.DestinationFolderId.HasValue)
            .Where(IsCompletedItemUnprocessed)
            .Where(NeedsEnrichmentPipelineWork)
            .OrderByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.Id)
            .ToList();
        return await FilterAutoTagEligiblePendingItemsAsync(completedItems, foldersById, cancellationToken);
    }

    private void LogCompletedDownloadEligibilityDiagnostics(
        List<DownloadQueueItem> completedItems,
        IReadOnlyDictionary<long, FolderDto>? foldersById)
    {
        if (completedItems.Count == 0)
        {
            return;
        }

        var missingDestination = completedItems.Count(item => !item.DestinationFolderId.HasValue);
        if (missingDestination > 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                WarningLogLevel,
                $"Automation: ignored {missingDestination} completed download item(s) without destination folder metadata."));
        }

        if (foldersById == null || foldersById.Count == 0)
        {
            return;
        }

        var ineligible = completedItems.Count(item =>
            item.DestinationFolderId.HasValue
            && foldersById.TryGetValue(item.DestinationFolderId.Value, out var folder)
            && !RequiresAutoTagProfile(folder));
        if (ineligible > 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Automation: ignored {ineligible} completed download item(s) for folders that do not require AutoTag profiles."));
        }
    }

    private async Task PersistPipelineCompletionMarkersAsync(
        PipelineRunContext context,
        PipelineWorkGroup group,
        CancellationToken cancellationToken)
    {
        var safeMarkers = await FilterCompletedMarkersReadyToPersistAsync(context, group, cancellationToken);
        MarkCompletedItemsAsProcessed(safeMarkers);
    }

    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> FilterCompletedMarkersReadyToPersistAsync(
        PipelineRunContext context,
        PipelineWorkGroup group,
        CancellationToken cancellationToken)
    {
        if (group.PendingCompletionMarkers.Count == 0)
        {
            return group.PendingCompletionMarkers;
        }

        var currentItems = await _queueRepository.GetTasksAsync(cancellationToken: cancellationToken);
        var currentByMarker = currentItems
            .Select(item => new { Marker = BuildCompletionMarker(item), Item = item })
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Marker))
            .ToDictionary(entry => entry.Marker, entry => entry.Item, StringComparer.OrdinalIgnoreCase);
        var safeMarkers = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        foreach (var (marker, updatedAt) in group.PendingCompletionMarkers)
        {
            if (!currentByMarker.TryGetValue(marker, out var currentItem))
            {
                safeMarkers[marker] = updatedAt;
                continue;
            }

            if (IsFinalizationComplete(currentItem.FinalizationStatus)
                || !HasExistingSourceUnderRoot(currentItem, context.DownloadRootPath))
            {
                safeMarkers[marker] = currentItem.UpdatedAt > updatedAt ? currentItem.UpdatedAt : updatedAt;
            }
        }

        var deferredCount = group.PendingCompletionMarkers.Count - safeMarkers.Count;
        if (deferredCount > 0)
        {
            _logger.LogWarning(
                "Post-download automation left {DeferredCount} completed download item(s) with source files still under the download root; they remain eligible for recovery.",
                deferredCount);
        }

        return safeMarkers;
    }

    private async Task<List<DownloadQueueItem>> RecoverMissingDestinationFoldersAsync(
        List<DownloadQueueItem> completedItems,
        CancellationToken cancellationToken)
    {
        if (completedItems.Count == 0 || !_libraryRepository.IsConfigured)
        {
            return completedItems;
        }

        var preferencesByPlaylist = new Dictionary<string, PlaylistWatchPreferenceDto?>(StringComparer.OrdinalIgnoreCase);
        var recoveredItems = new List<DownloadQueueItem>(completedItems.Count);
        foreach (var item in completedItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.DestinationFolderId.HasValue
                || string.IsNullOrWhiteSpace(item.PayloadJson)
                || string.IsNullOrWhiteSpace(item.QueueUuid)
                || !TryReadWatchlistContext(item.PayloadJson, out var source, out var playlistId))
            {
                recoveredItems.Add(item);
                continue;
            }

            var preferenceKey = $"{source.Trim().ToLowerInvariant()}|{playlistId.Trim()}";
            if (!preferencesByPlaylist.TryGetValue(preferenceKey, out var preference))
            {
                preference = await _libraryRepository.GetPlaylistWatchPreferenceAsync(
                    source,
                    playlistId,
                    cancellationToken);
                preferencesByPlaylist[preferenceKey] = preference;
            }

            if (preference?.DestinationFolderId is not long destinationFolderId)
            {
                recoveredItems.Add(item);
                continue;
            }

            await _queueRepository.UpdateQueueMetadataAsync(
                item.QueueUuid,
                item.QualityRank,
                item.ContentType,
                destinationFolderId,
                cancellationToken);

            if (QueuePayloadFileHelper.TryRewriteDestinationFolderId(item.PayloadJson, destinationFolderId, out var payloadJson))
            {
                await _queueRepository.UpdatePayloadAsync(item.QueueUuid, payloadJson, cancellationToken);
            }
            else
            {
                payloadJson = item.PayloadJson;
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Recovered destination folder {DestinationFolderId} for completed monitored download {QueueUuid} from playlist preference {Source}:{PlaylistId}.",
                    destinationFolderId,
                    item.QueueUuid,
                    source,
                    playlistId);
            }

            recoveredItems.Add(item with
            {
                DestinationFolderId = destinationFolderId,
                PayloadJson = payloadJson
            });
        }

        return recoveredItems;
    }

    private static bool TryReadWatchlistContext(string payloadJson, out string source, out string playlistId)
    {
        source = string.Empty;
        playlistId = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryGetPropertyIgnoreCase(root, "sourceIds", out var sourceIds)
                && sourceIds.ValueKind == JsonValueKind.Object
                && TryReadStringPropertyIgnoreCase(sourceIds, "watchlist_source", out source)
                && TryReadStringPropertyIgnoreCase(sourceIds, "watchlist_playlist", out playlistId))
            {
                return !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(playlistId);
            }

            var hasSource = TryReadStringPropertyIgnoreCase(root, "watchlistSource", out source)
                || TryReadStringPropertyIgnoreCase(root, "watchlist_source", out source);
            var hasPlaylist = TryReadStringPropertyIgnoreCase(root, "watchlistPlaylistId", out playlistId)
                || TryReadStringPropertyIgnoreCase(root, "watchlist_playlist", out playlistId);
            return hasSource && hasPlaylist
                && !string.IsNullOrWhiteSpace(source)
                && !string.IsNullOrWhiteSpace(playlistId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool IsCompletedItemUnprocessed(DownloadQueueItem item)
    {
        if (!IsFinalizationComplete(item.FinalizationStatus))
        {
            return true;
        }

        var marker = BuildCompletionMarker(item);
        if (string.IsNullOrWhiteSpace(marker))
        {
            return false;
        }

        if (!_processedCompletionByQueueItem.TryGetValue(marker, out var processedAt))
        {
            return true;
        }

        return item.UpdatedAt > processedAt;
    }

    private static bool NeedsEnrichmentPipelineWork(DownloadQueueItem item)
    {
        var status = item.EnrichmentStatus?.Trim().ToLowerInvariant();
        var enrichmentComplete = status is EnrichmentStatusCompleted or EnrichmentStatusNotRequired;
        return !enrichmentComplete || !IsFinalizationComplete(item.FinalizationStatus);
    }

    private static bool IsFinalizationRecoveryItem(DownloadQueueItem item)
    {
        var enrichmentStatus = item.EnrichmentStatus?.Trim().ToLowerInvariant();
        return (enrichmentStatus is EnrichmentStatusCompleted or EnrichmentStatusNotRequired)
            && !IsFinalizationComplete(item.FinalizationStatus);
    }

    private static PipelineEnrichmentResult? ResolveReusableEnrichmentResult(PipelineWorkGroup group)
    {
        if (group.PendingItems.Count == 0)
        {
            return null;
        }

        var statuses = group.PendingItems
            .Select(item => item.EnrichmentStatus?.Trim().ToLowerInvariant())
            .ToList();
        if (statuses.Any(status => status is not EnrichmentStatusCompleted and not EnrichmentStatusNotRequired))
        {
            return null;
        }

        var resultStatus = statuses.Contains(EnrichmentStatusCompleted, StringComparer.OrdinalIgnoreCase)
            ? AutoTagLiterals.CompletedStatus
            : "skipped_no_enrichment_tags";
        return new PipelineEnrichmentResult(resultStatus, SafeToContinue: true, SafeToPersist: true);
    }

    private static bool IsFinalizationComplete(string? finalizationStatus)
    {
        var normalized = finalizationStatus?.Trim().ToLowerInvariant();
        // "blocked" is terminal for pipeline purposes: the item was parked because its
        // staging artifact is unrecoverable, so no finalization/enrichment work remains.
        // "moved" is deliberately NOT complete: the move service marks it when files
        // moved and destinations were persisted, before ingestion verification.
        // Only orchestration's post-verification "verified" marking (or
        // not_required/blocked) completes finalization, so a crash after movement
        // re-enters the pipeline and verifies ingestion instead of stranding.
        return normalized is "verified" or "not_required" or FinalizationStatusBlocked;
    }

    private static Dictionary<string, DateTimeOffset> BuildCompletionMarkers(IEnumerable<DownloadQueueItem> items)
    {
        var markers = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var marker = BuildCompletionMarker(item);
            if (string.IsNullOrWhiteSpace(marker))
            {
                continue;
            }

            if (!markers.TryGetValue(marker, out var existing) || item.UpdatedAt > existing)
            {
                markers[marker] = item.UpdatedAt;
            }
        }

        return markers;
    }

    private void MarkCompletedItemsAsProcessed(IReadOnlyDictionary<string, DateTimeOffset> markers)
    {
        EnsureProcessedCompletionStateLoaded();
        var changed = false;
        foreach (var (marker, updatedAt) in markers)
        {
            if (string.IsNullOrWhiteSpace(marker))
            {
                continue;
            }

            if (!_processedCompletionByQueueItem.TryGetValue(marker, out var existing) || updatedAt > existing)
            {
                _processedCompletionByQueueItem[marker] = updatedAt;
                changed = true;
            }
        }

        if (changed)
        {
            PruneProcessedCompletionMarkers();
            SaveProcessedCompletionState();
        }
    }

    private static string BuildCompletionMarker(DownloadQueueItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.QueueUuid))
        {
            return $"queue:{item.QueueUuid.Trim()}";
        }

        return item.Id > 0 ? $"id:{item.Id}" : string.Empty;
    }

    private void EnsureProcessedCompletionStateLoaded()
    {
        if (_processedCompletionStateLoaded)
        {
            return;
        }

        lock (_processedCompletionStateLock)
        {
            if (_processedCompletionStateLoaded)
            {
                return;
            }

            try
            {
                if (File.Exists(_processedCompletionPath))
                {
                    var json = File.ReadAllText(_processedCompletionPath);
                    var state = JsonSerializer.Deserialize<ProcessedCompletionState>(json, ScheduleJsonOptions);
                    if (state?.ProcessedByQueueItem is { Count: > 0 })
                    {
                        _processedCompletionByQueueItem.Clear();
                        foreach (var (key, value) in state.ProcessedByQueueItem)
                        {
                            if (!string.IsNullOrWhiteSpace(key))
                            {
                                _processedCompletionByQueueItem[key] = value;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to load processed completion state.");
            }
            finally
            {
                _processedCompletionStateLoaded = true;
            }
        }
    }

    private void SaveProcessedCompletionState()
    {
        try
        {
            var snapshot = new ProcessedCompletionState
            {
                ProcessedByQueueItem = new Dictionary<string, DateTimeOffset>(_processedCompletionByQueueItem, StringComparer.OrdinalIgnoreCase)
            };
            var json = JsonSerializer.Serialize(snapshot, ScheduleJsonOptions);
            File.WriteAllText(_processedCompletionPath, json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to save processed completion state.");
        }
    }

    private void PruneProcessedCompletionMarkers()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-61);
        var staleKeys = _processedCompletionByQueueItem
            .Where(pair => pair.Value < cutoff)
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in staleKeys)
        {
            _processedCompletionByQueueItem.Remove(key);
        }
    }

    private async Task<List<DownloadQueueItem>> FilterAutoTagEligiblePendingItemsAsync(
        List<DownloadQueueItem> pendingItems,
        IReadOnlyDictionary<long, FolderDto>? foldersById,
        CancellationToken cancellationToken)
    {
        if (pendingItems.Count == 0 || !_libraryRepository.IsConfigured)
        {
            return pendingItems;
        }

        var effectiveFoldersById = foldersById;
        if (effectiveFoldersById is null || effectiveFoldersById.Count == 0)
        {
            var folders = await _libraryRepository.GetFoldersAsync(cancellationToken);
            effectiveFoldersById = folders.ToDictionary(folder => folder.Id);
        }

        return pendingItems
            .Where(item =>
                !item.DestinationFolderId.HasValue
                || !effectiveFoldersById.TryGetValue(item.DestinationFolderId.Value, out var folder)
                || RequiresAutoTagProfile(folder))
            .ToList();
    }

    private static List<string> ResolveExistingSourceAudioFilesUnderRoot(
        IEnumerable<DownloadQueueItem> items,
        string rootPath)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            foreach (var sourceFile in DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(item, rootPath))
            {
                files.Add(sourceFile);
            }
        }

        return files
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> ResolveRecordedSourceAudioFilesUnderRoot(
        IEnumerable<DownloadQueueItem> items,
        string rootPath)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            foreach (var sourceFile in DownloadStagingFileOwnership.ResolveOwnedStagingAudioFiles(
                         item,
                         rootPath,
                         requireExisting: false))
            {
                files.Add(sourceFile);
            }
        }

        return files
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool HasExistingSourceUnderRoot(DownloadQueueItem item, string rootPath)
        => DownloadStagingFileOwnership.HasOwnedStagingAudio(item, rootPath);

    private static void CollectFinalDestinationJsonPaths(string? finalDestinationsJson, HashSet<string> paths)
    {
        if (paths == null || string.IsNullOrWhiteSpace(finalDestinationsJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(finalDestinationsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var finalPath in root.EnumerateObject()
                         .Where(static finalDestinationEntry => finalDestinationEntry.Value.ValueKind == JsonValueKind.String)
                         .Select(static finalDestinationEntry => finalDestinationEntry.Value.GetString())
                         .Where(static finalPath => !string.IsNullOrWhiteSpace(finalPath))
                         .Select(static finalPath => finalPath!))
            {
                paths.Add(finalPath);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = ex;
            return;
        }
    }

    private static bool TryReadStringPropertyIgnoreCase(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!TryGetPropertyIgnoreCase(element, propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = property.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        value = raw;
        return true;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            value = property.Value;
            return true;
        }

        return false;
    }

    private static bool IsPathUnderRoot(string rootPath, string candidatePath)
    {
        return PathComparisonHelper.IsPathUnderRoot(rootPath, candidatePath);
    }

    private static TaggingProfile? ResolveProfileReference(IEnumerable<TaggingProfile> profiles, string? reference)
    {
        if (profiles == null || string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var value = reference.Trim();
        return profiles.FirstOrDefault(profile =>
            string.Equals(profile.Id, value, StringComparison.OrdinalIgnoreCase))
            ?? profiles.FirstOrDefault(profile =>
                string.Equals(profile.Name, value, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<List<EnhancementTarget>> ResolveEnhancementTargetsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!_libraryRepository.IsConfigured)
        {
            return new List<EnhancementTarget>();
        }

        var profileContext = await BuildAutomationProfileContextAsync(cancellationToken);
        var folders = profileContext.FoldersById.Values.ToList();
        Dictionary<string, string> schedules = profileContext.Defaults.LibrarySchedules
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var state = await LoadEnhancementScheduleStateAsync();
        var targets = new List<EnhancementTarget>();
        var dirtyState = false;
        var activeScheduleFolderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var folder in folders)
        {
            if (!TryBuildEnhancementTarget(folder, schedules, state, now, out var target, out var folderStateDirty))
            {
                continue;
            }

            dirtyState |= folderStateDirty;
            targets.Add(target);
            activeScheduleFolderIds.Add(target.FolderId);
        }

        dirtyState |= RemoveInactiveScheduleEntries(state.LastRunByFolderId, activeScheduleFolderIds);
        dirtyState |= RemoveInactiveScheduleEntries(state.LastScheduleByFolderId, activeScheduleFolderIds);

        if (dirtyState)
        {
            await SaveEnhancementScheduleStateAsync(state);
        }

        return targets;
    }

    private static bool TryBuildEnhancementTarget(
        FolderDto folder,
        Dictionary<string, string> schedules,
        EnhancementScheduleState state,
        DateTimeOffset now,
        out EnhancementTarget target,
        out bool stateDirty)
    {
        target = default!;
        stateDirty = false;
        if (!IsEnhancementEligibleFolder(folder))
        {
            return false;
        }

        var key = folder.Id.ToString();
        schedules.TryGetValue(key, out var rawSchedule);
        if (!TryParseScheduleInterval(rawSchedule, out var interval))
        {
            return false;
        }

        var scheduleToken = BuildScheduleStateToken(interval);
        var hasLastRun = state.LastRunByFolderId.TryGetValue(key, out var storedLastRun);
        if (!state.LastScheduleByFolderId.TryGetValue(key, out var existingScheduleToken)
            || !string.Equals(existingScheduleToken, scheduleToken, StringComparison.OrdinalIgnoreCase))
        {
            state.LastScheduleByFolderId[key] = scheduleToken;
            stateDirty = true;
        }

        // Seed first-run schedule baseline so newly scheduled folders do not run immediately.
        if (!hasLastRun)
        {
            storedLastRun = now;
            state.LastRunByFolderId[key] = storedLastRun;
            stateDirty = true;
        }

        var lastRun = (DateTimeOffset?)storedLastRun;
        var isDue = !lastRun.HasValue || (now - lastRun.Value) >= interval;
        target = new EnhancementTarget(
            key,
            folder.RootPath,
            folder.AutoTagProfileId,
            interval,
            isDue,
            lastRun);
        return true;
    }

    private static bool IsEnhancementEligibleFolder(FolderDto folder)
    {
        return folder.Enabled
               && folder.AutoTagEnabled
               && !string.IsNullOrWhiteSpace(folder.RootPath);
    }

    private static bool RequiresAutoTagProfile(FolderDto folder) =>
        ResolveFolderContentType(folder) is not FolderContentVideo and not FolderContentPodcast;

    private static string ResolveFolderContentType(FolderDto folder)
    {
        var normalizedDesiredQuality = (folder.DesiredQuality ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalizedDesiredQuality))
        {
            return FolderContentOther;
        }

        if (normalizedDesiredQuality.Contains(FolderContentAtmos, StringComparison.Ordinal))
        {
            return FolderContentAtmos;
        }

        if (normalizedDesiredQuality.Contains(FolderContentVideo, StringComparison.Ordinal))
        {
            return FolderContentVideo;
        }

        if (normalizedDesiredQuality.Contains(FolderContentPodcast, StringComparison.Ordinal))
        {
            return FolderContentPodcast;
        }

        if (normalizedDesiredQuality == "0")
        {
            var fallback = $"{folder.DisplayName} {folder.RootPath}".ToLowerInvariant();
            if (fallback.Contains(FolderContentVideo, StringComparison.Ordinal))
            {
                return FolderContentVideo;
            }

            if (fallback.Contains(FolderContentPodcast, StringComparison.Ordinal))
            {
                return FolderContentPodcast;
            }
        }

        return FolderContentOther;
    }

    private static bool RemoveInactiveScheduleEntries<TValue>(
        Dictionary<string, TValue> source,
        HashSet<string> activeScheduleFolderIds)
    {
        var staleKeys = source.Keys
            .Where(folderId => !activeScheduleFolderIds.Contains(folderId))
            .ToList();
        if (staleKeys.Count == 0)
        {
            return false;
        }

        foreach (var folderId in staleKeys)
        {
            source.Remove(folderId);
        }

        return true;
    }

    private static string BuildScheduleStateToken(TimeSpan interval)
    {
        return interval.Ticks.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryParseScheduleInterval(string? rawSchedule, out TimeSpan interval)
    {
        interval = default;

        if (string.IsNullOrWhiteSpace(rawSchedule))
        {
            return false;
        }

        var normalized = rawSchedule.Trim().ToLowerInvariant();
        var match = ScheduleTokenRegex.Match(normalized);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, out var amount)
            && amount > 0)
        {
            var unit = match.Groups[2].Value;
            interval = unit switch
            {
                "h" => TimeSpan.FromHours(amount),
                "d" => TimeSpan.FromDays(amount),
                "w" => TimeSpan.FromDays(amount * 7d),
                "m" => TimeSpan.FromDays(amount * 30d),
                _ => default
            };
            return interval > TimeSpan.Zero;
        }

        if (int.TryParse(normalized, out var days) && days > 0)
        {
            interval = TimeSpan.FromDays(days);
            return true;
        }

        return false;
    }

    private async Task<EnhancementScheduleState> LoadEnhancementScheduleStateAsync()
    {
        try
        {
            if (!File.Exists(_enhancementSchedulePath))
            {
                return new EnhancementScheduleState();
            }

            var json = await File.ReadAllTextAsync(_enhancementSchedulePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new EnhancementScheduleState();
            }

            var loaded = JsonSerializer.Deserialize<EnhancementScheduleState>(json, ScheduleJsonOptions);
            if (loaded == null)
            {
                return new EnhancementScheduleState();
            }

            loaded.LastRunByFolderId ??= new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            loaded.LastScheduleByFolderId ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load enhancement schedule state.");
            return new EnhancementScheduleState();
        }
    }

    private async Task UpdateEnhancementScheduleStateAsync(IEnumerable<EnhancementTarget> attemptedTargets, DateTimeOffset completedAtUtc)
    {
        var targets = attemptedTargets.ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var state = await LoadEnhancementScheduleStateAsync();
        foreach (var target in targets)
        {
            state.LastRunByFolderId[target.FolderId] = completedAtUtc;
        }

        await SaveEnhancementScheduleStateAsync(state);
    }

    private async Task SaveEnhancementScheduleStateAsync(EnhancementScheduleState state)
    {
        try
        {
            var json = JsonSerializer.Serialize(state, ScheduleJsonOptions);
            await File.WriteAllTextAsync(_enhancementSchedulePath, json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to save enhancement schedule state.");
        }
    }

    private Task WaitForJobCompletionAsync(AutoTagJob job, CancellationToken cancellationToken)
    {
        if (!IsJobRunning(job.Id))
        {
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource<AutoTagJob>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Handler(AutoTagJob completed)
        {
            if (string.Equals(completed.Id, job.Id, StringComparison.OrdinalIgnoreCase))
            {
                completion.TrySetResult(completed);
            }
        }

        _autoTagService.JobCompleted += Handler;

        // Handle race: job can complete between StartJob and event subscription.
        if (!IsJobRunning(job.Id))
        {
            _autoTagService.JobCompleted -= Handler;
            return Task.CompletedTask;
        }

        return WaitForCompletionAsync(job.Id, completion.Task, Handler, cancellationToken);
    }

    private async Task WaitForCompletionAsync(
        string jobId,
        Task completionTask,
        Action<AutoTagJob> handler,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var finishedTask = await Task.WhenAny(completionTask, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken));
                if (finishedTask == completionTask || !IsJobRunning(jobId))
                {
                    break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            _autoTagService.JobCompleted -= handler;
        }
    }

    private bool IsJobRunning(string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return false;
        }

        var job = _autoTagService.GetJob(jobId);
        return string.Equals(job?.Status, AutoTagLiterals.RunningStatus, StringComparison.OrdinalIgnoreCase);
    }
}
