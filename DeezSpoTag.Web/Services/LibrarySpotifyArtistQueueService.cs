using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Settings;
using System.Linq;
using System.Threading.Channels;

namespace DeezSpoTag.Web.Services;

public sealed class LibrarySpotifyArtistQueueService : BackgroundService
{
    private const string SpotifySource = "spotify";
    private const int DefaultBatchSize = 25;
    private const int MinBatchSize = 1;
    private const int MaxBatchSize = 500;
    private const int DefaultParallelWorkers = 4;
    private const int MaxParallelWorkers = 8;
    private const int MaxRetries = 3;
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5) };
    private static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DispatchInterval = TimeSpan.FromMilliseconds(120);
    private readonly LibraryRepository _repository;
    private readonly ArtistMetadataCacheRefreshService? _cacheRefresh;
    private readonly ArtistPageCacheRepository _cacheRepository;
    private readonly SpotifyArtistService _spotifyArtistService;
    private readonly SpotifyPathfinderMetadataClient _pathfinderMetadataClient;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly LibraryConfigStore _configStore;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<LibrarySpotifyArtistQueueService> _logger;
    private readonly Channel<QueueItem> _channel = Channel.CreateUnbounded<QueueItem>();
    private readonly Dictionary<long, QueueItem> _queueItems = new();
    private readonly object _queueLock = new();
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private CancellationTokenSource? _activeBatchCancellation;
    private long _clearGeneration;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);
    private DateTimeOffset _lastDispatchUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAuthUnavailableLogUtc = DateTimeOffset.MinValue;
    private string QueuePath => Path.Join(AppDataPaths.GetDataRoot(_environment), "spotify-artist-queue.json");

    public sealed class Dependencies
    {
        public required LibraryRepository Repository { get; init; }
        public ArtistMetadataCacheRefreshService? CacheRefresh { get; init; }
        public required ArtistPageCacheRepository CacheRepository { get; init; }
        public required SpotifyArtistService SpotifyArtistService { get; init; }
        public required SpotifyPathfinderMetadataClient PathfinderMetadataClient { get; init; }
        public required DeezSpoTagSettingsService SettingsService { get; init; }
        public required LibraryConfigStore ConfigStore { get; init; }
        public required IWebHostEnvironment Environment { get; init; }
    }

    public LibrarySpotifyArtistQueueService(
        Dependencies dependencies,
        ILogger<LibrarySpotifyArtistQueueService> logger)
    {
        _repository = dependencies.Repository;
        _cacheRefresh = dependencies.CacheRefresh;
        _cacheRepository = dependencies.CacheRepository;
        _spotifyArtistService = dependencies.SpotifyArtistService;
        _pathfinderMetadataClient = dependencies.PathfinderMetadataClient;
        _settingsService = dependencies.SettingsService;
        _configStore = dependencies.ConfigStore;
        _environment = dependencies.Environment;
        _logger = logger;
    }

    public async Task EnqueueMissingAsync(CancellationToken cancellationToken)
    {
        if (!_repository.IsConfigured)
        {
            return;
        }

        var artists = await _repository.GetArtistsAsync("all", cancellationToken);
        if (!artists.Any())
        {
            return;
        }

        var enqueued = await PersistentArtistQueueStore.EnqueueArtistsAsync(
            artists,
            static artist => artist.Id,
            static artist => artist.Name,
            async (artist, token) => await ShouldSkipAsync(artist.Id, token),
            static (artistId, artistName) => new QueueItem(artistId, artistName, 0),
            TryEnqueue,
            cancellationToken);

        if (enqueued > 0)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "info",
                $"Spotify artist fetch queued ({enqueued} artists)."));
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        RestorePersistentQueue();
        return base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// Drops every queued Spotify artist item for a full library clear. The generation
    /// stamp makes items already sitting in the channel, delayed retries, and in-flight
    /// batches harmless: they are skipped instead of resurrecting work for artist ids
    /// that no longer exist.
    /// </summary>
    public async Task ClearAllAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _clearGeneration);
        lock (_queueLock) _activeBatchCancellation?.Cancel();
        await _batchGate.WaitAsync(cancellationToken);
        try
        {
            lock (_queueLock)
            {
                _queueItems.Clear();
                PersistentArtistQueueStore.PersistQueueSnapshot(_queueItems, _queueLock, QueuePath);
            }
            while (_channel.Reader.TryRead(out _)) { }
        }
        finally { _batchGate.Release(); }
    }

    private void RestorePersistentQueue()
    {
        PersistentArtistQueueStore.RestoreAndReplaySnapshot(
            _channel,
            _queueItems,
            _queueLock,
            QueuePath,
            static item => item.ArtistId,
            static item => !string.IsNullOrWhiteSpace(item.ArtistName),
            _logger);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var configuredBatchSize = ResolveConfiguredBatchSize();
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Spotify artist metadata queue started with batch size {BatchSize} and interval {BatchIntervalSeconds}s.",
                configuredBatchSize,
                BatchInterval.TotalSeconds);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            QueueItem firstItem;
            try
            {
                firstItem = await _channel.Reader.ReadAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            configuredBatchSize = ResolveConfiguredBatchSize();
            await _batchGate.WaitAsync(stoppingToken);
            try
            {
                List<QueueItem> batch;
                lock (_queueLock)
                {
                    // The channel signals pending work, but discovery and persisted snapshot
                    // order are not alphabetical. Select the next ready batch by artist name.
                    batch = SelectAlphabeticalBatch(_queueItems.Values, configuredBatchSize, DateTimeOffset.UtcNow);
                }
                if (batch.Count == 0)
                {
                    // Preserve the existing retry/attention handling for a delayed notification.
                    lock (_queueLock)
                    {
                        if (_queueItems.TryGetValue(firstItem.ArtistId, out var current)
                            && current.ClearGeneration == firstItem.ClearGeneration)
                            batch.Add(current);
                    }
                }
                if (batch.Count == 0) continue;
                using var batchCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                lock (_queueLock) _activeBatchCancellation = batchCancellation;
                try
                {
                    await Parallel.ForEachAsync(batch,
                        new ParallelOptions
                        {
                            CancellationToken = batchCancellation.Token,
                            MaxDegreeOfParallelism = ResolveParallelWorkers(configuredBatchSize)
                        },
                        async (item, token) => await ProcessQueueItemAsync(item, token));
                }
                catch (OperationCanceledException) when (batchCancellation.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                {
                    // The full library clear canceled this batch and waits for this gate.
                }
                finally { lock (_queueLock) _activeBatchCancellation = null; }
            }
            finally { _batchGate.Release(); }

            await Task.Delay(BatchInterval, stoppingToken);
        }
    }

    private static List<QueueItem> SelectAlphabeticalBatch(
        IEnumerable<QueueItem> items, int batchSize, DateTimeOffset now)
        => items.Where(item => !item.NeedsAttention && !(item.NextAttemptUtc > now))
            .OrderBy(item => item.ArtistName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ArtistId)
            .Take(batchSize).ToList();

    private async Task ProcessQueueItemAsync(QueueItem item, CancellationToken cancellationToken)
    {
        try
        {
            if (item.ClearGeneration != Volatile.Read(ref _clearGeneration)) return;
            if (item.NeedsAttention) return;
            if (item.NextAttemptUtc > DateTimeOffset.UtcNow)
            {
                _ = EnqueueAfterDelayAsync(item, item.NextAttemptUtc.Value - DateTimeOffset.UtcNow);
                return;
            }
            if (await ShouldSkipAsync(item.ArtistId, cancellationToken))
            {
                CompleteItem(item);
                return;
            }

            if (!await _pathfinderMetadataClient.HasBlobBackedAuthContextAsync(cancellationToken))
            {
                var hasLibrespotAuth = await _pathfinderMetadataClient.HasLibrespotAuthContextAsync(cancellationToken);
                RequeueWithoutRetry(item, TimeSpan.FromSeconds(45));
                MaybeLogAuthUnavailable(hasLibrespotAuth);
                return;
            }

            await WaitForDispatchSlotAsync(cancellationToken);
            if (_cacheRefresh is null) throw new InvalidOperationException("Shared artist cache executor is unavailable.");
            var request = await _cacheRefresh.BuildAutomaticRequestAsync(item.ArtistId,
                ArtistCacheRefreshScope.Artwork | ArtistCacheRefreshScope.Biographies | ArtistCacheRefreshScope.ProviderMetadata, "spotify");
            var outcome = await _cacheRefresh.RefreshArtistWithOutcomeAsync(request, cancellationToken);
            if (outcome.IsComplete) CompleteItem(item);
            else ScheduleRetry(item, string.Join(", ", outcome.UnresolvedWork.Select(work => $"{work.Stage}: {work.Status}")));
            return;

        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Spotify artist fetch timed out/canceled for {ArtistName}; scheduling retry.", item.ArtistName);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "warn",
                $"Spotify artist fetch canceled for {item.ArtistName}; retry scheduled."));
            ScheduleRetry(item, "request canceled or timed out");
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            _logger.LogWarning(ex, "Spotify artist fetch failed for {ArtistName}", item.ArtistName);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "error",
                $"Spotify artist fetch failed for {item.ArtistName}: {ex.Message}"));
            ScheduleRetry(item, ex.Message);
        }
    }

    private void ScheduleRetry(QueueItem item, string reason)
    {
        if (item.ClearGeneration != Volatile.Read(ref _clearGeneration)) return;
        var nextRetry = item.Retry + 1;
        if (nextRetry > MaxRetries)
        {
            _logger.LogWarning("Giving up on Spotify fetch for {ArtistName} after {MaxRetries} retries", item.ArtistName, MaxRetries);
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                DateTimeOffset.UtcNow,
                "warn",
                $"Spotify fetch gave up for {item.ArtistName} after {MaxRetries} retries ({reason})."));
            lock (_queueLock)
            {
                if (item.ClearGeneration != _clearGeneration) return;
                _queueItems[item.ArtistId] = item with { NeedsAttention = true, Reason = reason, Retry = nextRetry };
                PersistentArtistQueueStore.PersistRetainedQueueSnapshot(_queueItems, _queueLock, QueuePath, _logger);
            }
            return;
        }

        var delay = RetryDelays[Math.Min(nextRetry - 1, RetryDelays.Length - 1)];
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Scheduling retry {Retry}/{Max} for {ArtistName} in {Delay}", nextRetry, MaxRetries, item.ArtistName, delay);
        }

        var retryItem = item with { Retry = nextRetry, NextAttemptUtc = DateTimeOffset.UtcNow + delay, Reason = reason };
        lock (_queueLock)
        {
            if (item.ClearGeneration != _clearGeneration) return;
            _queueItems[retryItem.ArtistId] = retryItem;
            PersistentArtistQueueStore.PersistRetainedQueueSnapshot(_queueItems, _queueLock, QueuePath, _logger);
        }

        _ = EnqueueAfterDelayAsync(retryItem, delay);
    }

    private void RequeueWithoutRetry(QueueItem item, TimeSpan delay)
    {
        if (item.ClearGeneration != Volatile.Read(ref _clearGeneration)) return;
        lock (_queueLock)
        {
            if (item.ClearGeneration != _clearGeneration) return;
            item = item with { NextAttemptUtc = DateTimeOffset.UtcNow + delay };
            _queueItems[item.ArtistId] = item;
            PersistentArtistQueueStore.PersistRetainedQueueSnapshot(_queueItems, _queueLock, QueuePath, _logger);
        }

        _ = EnqueueAfterDelayAsync(item, delay);
    }

    private async Task EnqueueAfterDelayAsync(QueueItem item, TimeSpan delay)
    {
        await Task.Delay(delay);
        _channel.Writer.TryWrite(item);
    }

    private void MaybeLogAuthUnavailable(bool hasLibrespotAuth)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastAuthUnavailableLogUtc < TimeSpan.FromMinutes(2))
        {
            return;
        }

        _lastAuthUnavailableLogUtc = now;
        if (hasLibrespotAuth)
        {
            _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
                now,
                "info",
                "Spotify artist queue paused: librespot is connected, but web-player cookies are required for artist metadata."));
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Spotify artist queue paused: librespot is connected, but web-player auth context is required for artist metadata.");
            }
            return;
        }

        _configStore.AddLog(new LibraryConfigStore.LibraryLogEntry(
            now,
            "info",
            "Spotify artist queue paused: waiting for valid Spotify web-player auth context."));
        _logger.LogWarning("Spotify artist queue paused: no valid Spotify web-player auth context.");
    }

    private async Task<bool> ShouldSkipAsync(long artistId, CancellationToken token)
        => _cacheRefresh is not null && await _cacheRefresh.IsCompleteAsync(
            await _cacheRefresh.BuildAutomaticRequestAsync(artistId,
                ArtistCacheRefreshScope.Artwork | ArtistCacheRefreshScope.Biographies | ArtistCacheRefreshScope.ProviderMetadata, "spotify"), token);

    private bool TryEnqueue(QueueItem item)
    {
        item = item with { ClearGeneration = Volatile.Read(ref _clearGeneration) };
        return PersistentArtistQueueStore.TryEnqueue(
            item,
            _channel,
            _queueItems,
            _queueLock,
            QueuePath,
            static queuedItem => queuedItem.ArtistId);
    }

    private void CompleteItem(QueueItem item)
    {
        if (item.ClearGeneration != Volatile.Read(ref _clearGeneration)) return;
        PersistentArtistQueueStore.CompleteItem(
            item,
            _queueItems,
            _queueLock,
            QueuePath,
            static queuedItem => queuedItem.ArtistId);
    }

    private async Task WaitForDispatchSlotAsync(CancellationToken cancellationToken)
    {
        await _dispatchGate.WaitAsync(cancellationToken);
        try
        {
            var sinceLastDispatch = DateTimeOffset.UtcNow - _lastDispatchUtc;
            if (sinceLastDispatch < DispatchInterval)
            {
                await Task.Delay(DispatchInterval - sinceLastDispatch, cancellationToken);
            }

            _lastDispatchUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private int ResolveConfiguredBatchSize()
    {
        try
        {
            var settings = _settingsService.LoadSettings();
            var configured = settings.SpotifyArtistMetadataFetchBatchSize;
            if (configured < MinBatchSize)
            {
                return DefaultBatchSize;
            }

            return Math.Clamp(configured, MinBatchSize, MaxBatchSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to read Spotify artist metadata batch size setting; using default.");
            return DefaultBatchSize;
        }
    }

    private static int ResolveParallelWorkers(int batchSize)
    {
        if (batchSize <= 1)
        {
            return 1;
        }

        // Keep concurrency bounded while still allowing parallel in-flight fetches.
        return Math.Clamp(Math.Min(DefaultParallelWorkers, batchSize), 1, MaxParallelWorkers);
    }

    private sealed record QueueItem(long ArtistId, string ArtistName, int Retry = 0, DateTimeOffset? NextAttemptUtc = null, bool NeedsAttention = false, string? Reason = null, long ClearGeneration = 0);
}
