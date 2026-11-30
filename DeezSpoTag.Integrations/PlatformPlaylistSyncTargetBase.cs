namespace DeezSpoTag.Integrations;

/// <summary>
/// Shared state for streaming-platform playlist destinations: an API transport, a refreshing
/// credentials delegate, and the platform target kind. Protocol-specific reads and writes stay
/// in each provider's target.
/// </summary>
public abstract class PlatformPlaylistSyncTargetBase<TCredentials>
{
    private readonly Func<CancellationToken, Task<TCredentials?>> _credentials;

    protected PlatformPlaylistSyncTargetBase(
        TargetApiTransport transport,
        Func<CancellationToken, Task<TCredentials?>> credentials)
    {
        Transport = transport;
        _credentials = credentials;
    }

    protected TargetApiTransport Transport { get; }

    public PlaylistTargetKind TargetKind => PlaylistTargetKind.Platform;

    protected async Task<TCredentials?> ResolveAsync(CancellationToken cancellationToken)
        => await _credentials(cancellationToken);

    protected async Task<TargetPlaylistLookup<string>> FindPlaylistCoreAsync(
        string? playlistId,
        string name,
        TCredentials credentials,
        Func<string, TCredentials, CancellationToken, Task<TargetPlaylistLookup<string>>> findById,
        Func<string, TCredentials, CancellationToken, Task<TargetPlaylistLookup<string>>> findByName,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(playlistId))
        {
            return await findById(playlistId, credentials, cancellationToken);
        }
        return await findByName(name, credentials, cancellationToken);
    }

    protected static async Task<PlaylistMembershipWriteResult?> GuardMembershipWriteAsync(
        bool usable,
        string notAuthorizedMessage,
        Func<CancellationToken, Task<PlaylistMembershipWriteResult?>> removeStaleItems,
        CancellationToken cancellationToken)
    {
        if (!usable)
        {
            return PlaylistMembershipWriteResult.Failed(notAuthorizedMessage);
        }
        return await removeStaleItems(cancellationToken);
    }
}
