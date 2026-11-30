namespace DeezSpoTag.Services.Download.Shared.Utils;

/// <summary>
/// The one implementation of ordered segment assembly: write to a sibling .partial file, verify
/// the inputs, then move it into place. A failed assembly leaves the destination untouched.
/// </summary>
public static class SegmentFileAssembler
{
    public static async Task MergeSegmentsAsync(
        IReadOnlyList<string> segmentPaths,
        string outputPath,
        string missingSegmentMessage,
        string? emptyOutputMessage,
        CancellationToken cancellationToken)
    {
        var partialPath = outputPath + ".partial";
        DownloadFileUtilities.TryDeleteFile(partialPath);
        try
        {
            await using (var output = new FileStream(
                partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                foreach (var segmentPath in segmentPaths)
                {
                    var segmentInfo = new FileInfo(segmentPath);
                    if (!segmentInfo.Exists || segmentInfo.Length <= 0)
                    {
                        throw new InvalidDataException(missingSegmentMessage);
                    }
                    await using var input = new FileStream(
                        segmentPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 81920, useAsync: true);
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            if (emptyOutputMessage is not null && new FileInfo(partialPath).Length <= 0)
            {
                throw new InvalidDataException(emptyOutputMessage);
            }
            File.Move(partialPath, outputPath, overwrite: true);
        }
        catch
        {
            DownloadFileUtilities.TryDeleteFile(partialPath);
            throw;
        }
    }
}
