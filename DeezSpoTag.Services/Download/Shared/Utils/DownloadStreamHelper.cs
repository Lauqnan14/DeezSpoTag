using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeezSpoTag.Services.Download.Shared.Utils;

public static class DownloadStreamHelper
{
    private const int MaxTransferAttempts = 4;
    private const string InconsistentRangeMessage = "Audio server returned an inconsistent resumed range.";

    private sealed record TransferCheckpoint(string Fingerprint, string Validator, long Total);

    private sealed record TransferTarget(string OutputPath, string PartialPath, string CheckpointPath, string Fingerprint);

    private sealed record ResumeState(TransferCheckpoint? Checkpoint, long Offset);

    private sealed record TransferAttemptContext(
        HttpClient Client,
        string Url,
        TransferTarget Target,
        ResumeState Resume,
        Func<HttpRequestMessage>? RequestFactory,
        Func<double, double, Task>? ProgressCallback,
        Action? OnFirstByte,
        CancellationToken CancellationToken,
        int Attempt,
        TimeSpan RetryDelay);

    private sealed record TransferAttemptResult(bool Completed, TimeSpan? RetryDelay);

    /// <summary>Keep interrupted bytes only when the server can validate their representation.</summary>
    public static async Task DownloadFileAsync(
        HttpClient client, string url, string outputPath,
        Func<double, double, Task>? progressCallback, CancellationToken cancellationToken,
        Func<HttpRequestMessage>? requestFactory = null, Action? onFirstByte = null)
    {
        var partial = outputPath + ".partial";
        var target = new TransferTarget(
            outputPath,
            partial,
            partial + ".checkpoint.json",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))));
        var firstByteReported = 0;
        Action? reportFirstByte = onFirstByte is null ? null
            : () =>
            {
                if (Interlocked.Exchange(ref firstByteReported, 1) == 0)
                    onFirstByte();
            };
        for (var attempt = 0; attempt < MaxTransferAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resume = await ReadResumeStateAsync(target, cancellationToken);
            var attemptContext = new TransferAttemptContext(
                client,
                url,
                target,
                resume,
                requestFactory,
                progressCallback,
                reportFirstByte,
                cancellationToken,
                attempt,
                TimeSpan.FromMilliseconds(500 * (attempt + 1)));
            var result = await TryDownloadAttemptAsync(attemptContext);
            if (result.Completed)
            {
                return;
            }

            if (result.RetryDelay is { } retryDelay)
            {
                await Task.Delay(retryDelay, cancellationToken);
            }
        }

        throw new InvalidOperationException("Audio transfer retry budget was exhausted without a terminal result.");
    }

    private static async Task<ResumeState> ReadResumeStateAsync(TransferTarget target, CancellationToken cancellationToken)
    {
        TransferCheckpoint? checkpoint = null;
        if (File.Exists(target.CheckpointPath))
        {
            try
            {
                checkpoint = JsonSerializer.Deserialize<TransferCheckpoint>(
                    await File.ReadAllTextAsync(target.CheckpointPath, cancellationToken));
            }
            catch (JsonException)
            {
                // A corrupt checkpoint must not fail the download; remove it so the next
                // attempt starts clean instead of re-reading the same invalid file.
                File.Delete(target.CheckpointPath);
            }
        }

        var offset = File.Exists(target.PartialPath) ? new FileInfo(target.PartialPath).Length : 0;
        if (checkpoint?.Fingerprint != target.Fingerprint
            || string.IsNullOrWhiteSpace(checkpoint.Validator)
            || offset <= 0
            || checkpoint.Total <= offset)
        {
            offset = 0;
            File.Delete(target.PartialPath);
            File.Delete(target.CheckpointPath);
            checkpoint = null;
        }

        return new ResumeState(checkpoint, offset);
    }

    private static async Task<(HttpResponseMessage Response, long Offset)> SendTransferRequestAsync(TransferAttemptContext attempt)
    {
        using var request = attempt.RequestFactory?.Invoke() ?? new HttpRequestMessage(HttpMethod.Get, attempt.Url);
        var offset = attempt.Resume.Offset;
        if (offset > 0 && attempt.Resume.Checkpoint is { } checkpoint)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            request.Headers.TryAddWithoutValidation("If-Range", checkpoint.Validator);
        }

        var response = await attempt.Client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, attempt.CancellationToken);
        return (response, offset);
    }

    private static async Task<TransferAttemptResult> TryDownloadAttemptAsync(TransferAttemptContext attempt)
    {
        var retryDelay = attempt.RetryDelay;
        try
        {
            var transfer = await SendTransferRequestAsync(attempt);
            using var response = transfer.Response;
            var offset = transfer.Offset;
            if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                File.Delete(attempt.Target.PartialPath);
                File.Delete(attempt.Target.CheckpointPath);
                if (attempt.Attempt + 1 < MaxTransferAttempts)
                {
                    return new TransferAttemptResult(false, null);
                }
                response.EnsureSuccessStatusCode();
            }

            retryDelay = ResolveTransferRetryDelay(response, retryDelay);
            response.EnsureSuccessStatusCode();
            var validator = response.Headers.ETag is { IsWeak: false } etag
                ? etag.ToString()
                : response.Content.Headers.LastModified?.ToString("R");
            var range = response.Content.Headers.ContentRange;
            if (offset > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                offset = 0;
            }

            if (response.StatusCode == HttpStatusCode.PartialContent
                && !IsConsistentPartialRange(range, offset, validator, attempt.Resume.Checkpoint?.Validator, attempt.Resume.Checkpoint?.Total))
            {
                File.Delete(attempt.Target.PartialPath);
                File.Delete(attempt.Target.CheckpointPath);
                if (attempt.Attempt + 1 < MaxTransferAttempts)
                {
                    return new TransferAttemptResult(false, null);
                }
                throw new InvalidDataException(InconsistentRangeMessage);
            }

            var total = response.StatusCode == HttpStatusCode.PartialContent
                ? range?.Length ?? throw new InvalidDataException(InconsistentRangeMessage)
                : response.Content.Headers.ContentLength;
            if (total == 0)
            {
                throw new InvalidDataException("Audio server returned an empty file.");
            }

            await WriteTransferAsync(response, attempt.Target, offset, total, validator,
                attempt.ProgressCallback, attempt.CancellationToken, attempt.OnFirstByte);
            File.Move(attempt.Target.PartialPath, attempt.Target.OutputPath, overwrite: true);
            File.Delete(attempt.Target.CheckpointPath);
            return new TransferAttemptResult(true, null);
        }
        catch (Exception ex) when (attempt.Attempt + 1 < MaxTransferAttempts
            && !attempt.CancellationToken.IsCancellationRequested
            && IsRetryableTransferException(ex))
        {
            return new TransferAttemptResult(false, retryDelay);
        }
    }

    private static bool IsConsistentPartialRange(
        ContentRangeHeaderValue? range,
        long offset,
        string? validator,
        string? expectedValidator,
        long? expectedTotal)
        => range?.From == offset
            && range.Length.HasValue
            && (offset == 0
                || (string.Equals(validator, expectedValidator, StringComparison.Ordinal)
                    && range.Length == expectedTotal));

    private static TimeSpan ResolveTransferRetryDelay(HttpResponseMessage response, TimeSpan defaultDelay)
    {
        var advertisedDelay = ZarzSignedSessionContract.ReadRetryAfterSeconds(response, null);
        return advertisedDelay > 0 ? TimeSpan.FromSeconds(advertisedDelay.Value) : defaultDelay;
    }

    private static async Task WriteTransferAsync(
        HttpResponseMessage response,
        TransferTarget target,
        long offset,
        long? total,
        string? validator,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken,
        Action? onFirstByte)
    {
        if (!string.IsNullOrWhiteSpace(validator) && total > 0)
        {
            await File.WriteAllTextAsync(
                target.CheckpointPath,
                JsonSerializer.Serialize(new TransferCheckpoint(target.Fingerprint, validator, total.Value)),
                cancellationToken);
        }
        else
        {
            File.Delete(target.CheckpointPath);
        }

        await using (var file = new FileStream(
            target.PartialPath,
            offset > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            true))
        {
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await CopyToAsyncWithProgress(input, file, total, progressCallback, cancellationToken, offset, onFirstByte);
            await file.FlushAsync(cancellationToken);
            if (file.Length <= 0 || (total.HasValue && file.Length != total.Value))
            {
                throw new IOException("Audio transfer ended before the declared file size was received.");
            }
        }
    }

    private static bool IsRetryableTransferException(Exception exception)
        => exception is IOException or InvalidDataException or TaskCanceledException
            || exception is HttpRequestException http
                && (http.StatusCode is null
                    || http.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                    || (int)http.StatusCode >= 500);

    public static async Task CopyToAsyncWithProgress(
        Stream input,
        Stream output,
        long? totalBytes,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken,
        long initialBytes = 0,
        Action? onFirstByte = null)
    {
        var buffer = new byte[81920];
        long readTotal = initialBytes;
        var progressState = new ProgressState();

        if (progressCallback != null)
        {
            await progressCallback(0, 0);
        }

        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (readTotal == initialBytes)
            {
                onFirstByte?.Invoke();
            }
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            readTotal += read;
            UpdateSpeed(progressState, read);
            await ReportProgressIfNeeded(progressCallback, totalBytes, readTotal, progressState);
        }

        if (progressCallback != null)
        {
            await progressCallback(95, 0);
        }
    }

    private sealed class ProgressState
    {
        public int LastPercent { get; set; } = -1;
        public DateTimeOffset LastReportAt { get; set; } = DateTimeOffset.UtcNow;
        public long SpeedWindowBytes { get; set; }
        public DateTimeOffset SpeedWindowStart { get; set; } = DateTimeOffset.UtcNow;
        public double CurrentSpeedMbps { get; set; }
    }

    private static void UpdateSpeed(ProgressState state, int read)
    {
        state.SpeedWindowBytes += read;
        var now = DateTimeOffset.UtcNow;
        var speedWindowSeconds = (now - state.SpeedWindowStart).TotalSeconds;
        if (speedWindowSeconds < 1)
        {
            return;
        }

        var bytesPerSecond = state.SpeedWindowBytes / speedWindowSeconds;
        state.CurrentSpeedMbps = (bytesPerSecond * 8) / 1024 / 1024;
        state.SpeedWindowBytes = 0;
        state.SpeedWindowStart = now;
    }

    private static async Task ReportProgressIfNeeded(
        Func<double, double, Task>? progressCallback,
        long? totalBytes,
        long readTotal,
        ProgressState state)
    {
        if (progressCallback == null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (totalBytes.HasValue && totalBytes.Value > 0)
        {
            var percent = Math.Min(95, (int)Math.Floor(readTotal * 100d / totalBytes.Value));
            if (percent != state.LastPercent || (now - state.LastReportAt).TotalSeconds >= 1)
            {
                state.LastPercent = percent;
                state.LastReportAt = now;
                await progressCallback(percent, state.CurrentSpeedMbps);
            }

            return;
        }

        if ((now - state.LastReportAt).TotalSeconds >= 1)
        {
            state.LastReportAt = now;
            await progressCallback(0, state.CurrentSpeedMbps);
        }
    }
}
