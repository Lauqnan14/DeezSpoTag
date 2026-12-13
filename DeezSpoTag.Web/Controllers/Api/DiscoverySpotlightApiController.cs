using DeezSpoTag.Web.Services.DiscoverySpotlight;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>
/// Cache-first Discovery Spotlight set. The server owns generation,
/// ordering and watch history; the homepage hero renders the same held set
/// and only reports impressions back here.
/// </summary>
[ApiController]
[LocalApiAuthorize]
[AutoValidateAntiforgeryToken]
[Route("api/discovery-spotlight")]
public sealed class DiscoverySpotlightApiController : ControllerBase
{
    private readonly DiscoverySpotlightService _service;

    public DiscoverySpotlightApiController(DiscoverySpotlightService service)
    {
        _service = service;
    }

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] bool refresh = false, CancellationToken cancellationToken = default)
    {
        var response = await _service.GetAsync(refresh, cancellationToken);
        return Ok(response);
    }

    [HttpPost("impressions")]
    public async Task<IActionResult> RecordImpression(
        [FromBody] DiscoveryImpressionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.GenerationId) || string.IsNullOrWhiteSpace(request.CanonicalKey))
        {
            return BadRequest(new { recorded = false });
        }

        var recorded = await _service.RecordImpressionAsync(request.GenerationId, request.CanonicalKey, cancellationToken);
        return Ok(new { recorded });
    }

    [HttpPost("import-legacy")]
    public async Task<IActionResult> ImportLegacyHistory(
        [FromBody] DiscoveryLegacyImportRequest request,
        CancellationToken cancellationToken)
    {
        var imported = await _service.ImportLegacyHistoryAsync(
            request.GenerationId,
            request.Keys,
            cancellationToken);
        return Ok(new { imported });
    }
}

public sealed record DiscoveryImpressionRequest(string? GenerationId, string? CanonicalKey);

public sealed record DiscoveryLegacyImportRequest(string? GenerationId, IReadOnlyList<string>? Keys);
