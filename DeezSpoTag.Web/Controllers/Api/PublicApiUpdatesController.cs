using DeezSpoTag.Web.Services.Updates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>
/// Settings surface for public download API definitions: check the upstream
/// Mornye extension registry for newer manifests, apply data-only updates, roll
/// back, and toggle optional automatic updates. Mutating, unlike the anonymous
/// app-version endpoint, so it requires a signed-in session plus antiforgery.
/// </summary>
[ApiController]
[Authorize]
[AutoValidateAntiforgeryToken]
[Route("api/public-api-updates")]
public sealed class PublicApiUpdatesController : ControllerBase
{
    private readonly PublicApiUpdateService _updateService;

    public PublicApiUpdatesController(PublicApiUpdateService updateService)
    {
        _updateService = updateService;
    }

    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var status = await _updateService.GetStatusAsync(cancellationToken);
        return Ok(ToResponse(status));
    }

    [HttpPost("check")]
    public async Task<IActionResult> Check(CancellationToken cancellationToken)
    {
        var status = await _updateService.CheckAsync(force: true, cancellationToken);
        return Ok(ToResponse(status));
    }

    [HttpPost("apply/{slug}")]
    public async Task<IActionResult> Apply(
        string slug,
        [FromBody] PublicApiApplyRequest? request,
        CancellationToken cancellationToken)
    {
        try
        {
            await _updateService.ApplyAsync(slug, request?.AcknowledgeProtocolChange == true, cancellationToken);
        }
        catch (PublicApiProtocolUpdateException ex)
        {
            return Conflict(new { error = ex.Message, code = "protocol_update_requires_acknowledgement", slug = ex.Slug });
        }
        catch (PublicApiUpdateConflictException ex)
        {
            return Conflict(new { error = ex.Message, code = "downloads_active", slug = ex.Slug });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }

        var status = await _updateService.GetStatusAsync(cancellationToken);
        return Ok(ToResponse(status));
    }

    [HttpPost("rollback/{slug}")]
    public async Task<IActionResult> Rollback(string slug, CancellationToken cancellationToken)
    {
        try
        {
            await _updateService.RollbackAsync(slug, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return BadRequest(new { error = ex.Message });
        }

        var status = await _updateService.GetStatusAsync(cancellationToken);
        return Ok(ToResponse(status));
    }

    [HttpPost("auto-update")]
    public async Task<IActionResult> SetAutoUpdate(
        [FromBody] PublicApiAutoUpdateRequest request,
        CancellationToken cancellationToken)
    {
        _updateService.SetAutoUpdateEnabled(request.Enabled);
        var status = await _updateService.GetStatusAsync(cancellationToken);
        return Ok(new
        {
            autoUpdateEnabled = request.Enabled,
            status = ToResponse(status)
        });
    }

    private object ToResponse(PublicApiUpdateStatus status) => new
    {
        providers = status.Providers.Select(p => new
        {
            slug = p.Slug,
            serviceName = p.ServiceName,
            currentAppVersion = p.CurrentAppVersion,
            currentExtensionVersion = p.CurrentExtensionVersion,
            latestExtensionVersion = p.LatestExtensionVersion,
            latestAppVersion = p.LatestAppVersion,
            updateAvailable = p.UpdateAvailable,
            protocolBlocked = p.ProtocolBlocked,
            latestProtocolFeatures = p.LatestProtocolFeatures,
            hasPreviousDefinition = p.HasPreviousDefinition,
            error = p.Error
        }),
        checkedUtc = status.CheckedUtc,
        isStale = status.IsStale,
        autoUpdateEnabled = _updateService.IsAutoUpdateEnabled()
    };

    public sealed class PublicApiApplyRequest
    {
        public bool AcknowledgeProtocolChange { get; set; }
    }

    public sealed class PublicApiAutoUpdateRequest
    {
        public bool Enabled { get; set; }
    }
}
