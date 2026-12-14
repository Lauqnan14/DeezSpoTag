using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// The single eligibility decision behind every public API health-alert gate (provider
/// production, durable job application and immediately before sending). A public source's
/// offline/recovery alerts are relevant only while that source is actually in use:
/// it must be part of the selected download mode (the same
/// <see cref="DownloadSourceOrder.ResolveAutoSources"/> selection the download engine
/// walks), the verified public session must still be usable, and — for Deezer, whose
/// engine authenticates with the saved private login first — no usable private login may
/// be saved. The other public download services have no private-login download route
/// (their catalog credentials do not replace the public route), so no private check
/// applies to them. Verification-required notices, public API definition updates and
/// unrelated event kinds never consult this decision.
///
/// The peek only reads saved session state; it never initiates verification or refresh
/// work, and every failure fails closed.
/// </summary>
public sealed class PublicApiNotificationEligibility
{
    private readonly Func<string, CancellationToken, Task<bool>> _peekUsableSession;
    private readonly Func<IReadOnlyList<string>> _selectedSourceSlugs;
    private readonly Func<CancellationToken, Task<bool>> _hasPrivateDeezerLogin;
    private readonly ILogger<PublicApiNotificationEligibility> _logger;

    public PublicApiNotificationEligibility(
        ZarzSignedSessionCoordinator sessions,
        DeezSpoTagSettingsService settings,
        ILoginStorageService? deezerLoginStorage = null,
        ILogger<PublicApiNotificationEligibility>? logger = null)
        : this(
            (slug, token) => sessions.PeekUsableSessionAsync(slug, token),
            () => ResolveSelectedSourceSlugs(settings),
            token => HasPrivateDeezerLoginAsync(deezerLoginStorage, token),
            logger)
    {
    }

    internal PublicApiNotificationEligibility(
        Func<string, CancellationToken, Task<bool>> peekUsableSession,
        Func<IReadOnlyList<string>> selectedSourceSlugs,
        Func<CancellationToken, Task<bool>>? hasPrivateDeezerLogin = null,
        ILogger<PublicApiNotificationEligibility>? logger = null)
    {
        _peekUsableSession = peekUsableSession ?? throw new ArgumentNullException(nameof(peekUsableSession));
        _selectedSourceSlugs = selectedSourceSlugs ?? throw new ArgumentNullException(nameof(selectedSourceSlugs));
        _hasPrivateDeezerLogin = hasPrivateDeezerLogin ?? (_ => Task.FromResult(false));
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PublicApiNotificationEligibility>.Instance;
    }

    public async Task<bool> IsEligibleAsync(string platform, CancellationToken cancellationToken)
    {
        var slug = (platform ?? string.Empty).Trim().ToLowerInvariant();
        if (slug.Length == 0) return false;
        try
        {
            if (!_selectedSourceSlugs().Contains(slug, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(slug, "deezer", StringComparison.Ordinal)
                && await _hasPrivateDeezerLogin(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            return await _peekUsableSession(slug, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Public API notification eligibility check failed for {Platform}; suppressing the health alert.", slug);
            return false;
        }
    }

    private static string[] ResolveSelectedSourceSlugs(DeezSpoTagSettingsService settings)
        => DownloadSourceOrder.ResolveAutoSources(settings.LoadSettings(), includeDeezer: true)
            .Select(DownloadSourceOrder.DecodeAutoSource)
            .Select(static step => step.Source)
            .Where(static source => !string.IsNullOrWhiteSpace(source))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static async Task<bool> HasPrivateDeezerLoginAsync(
        ILoginStorageService? deezerLoginStorage, CancellationToken cancellationToken)
    {
        if (deezerLoginStorage is null) return false;
        cancellationToken.ThrowIfCancellationRequested();
        var login = await deezerLoginStorage.LoadLoginCredentialsAsync().ConfigureAwait(false);
        return WatchlistPublicApiReadinessService.IsUsableDeezerLogin(login);
    }
}
