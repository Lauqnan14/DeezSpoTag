using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Controllers.Api;

/// <summary>
/// Manual album-edition merge surface used by the Artist's Library page. Preview is a
/// separate call so the user sees every move and overlap before anything is written;
/// apply re-runs the preview and refuses to continue if it changed in the meantime.
/// </summary>
[Route("api/library/album-merge")]
[ApiController]
[Authorize]
[AutoValidateAntiforgeryToken]
public sealed class LibraryAlbumMergeApiController : ControllerBase
{
    private readonly LibraryAlbumMergeService _service;
    private readonly ILogger<LibraryAlbumMergeApiController> _logger;

    public LibraryAlbumMergeApiController(
        LibraryAlbumMergeService service,
        ILogger<LibraryAlbumMergeApiController> logger)
    {
        _service = service;
        _logger = logger;
    }

    public sealed record ApplyRequest(LibraryAlbumMergeService.AlbumMergeRequest? Preview, string? Fingerprint);

    [HttpGet("{artistId:long}/options")]
    public async Task<IActionResult> GetOptions(
        long artistId, [FromQuery] long? folderId, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.GetOptionsAsync(artistId, folderId, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(
        [FromBody] LibraryAlbumMergeService.AlbumMergeRequest? request,
        CancellationToken cancellationToken)
    {
        if (request == null)
        {
            return BadRequest(new { error = "A merge selection is required." });
        }

        try
        {
            return Ok(await _service.BuildPreviewAsync(request, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("apply")]
    public async Task<IActionResult> Apply([FromBody] ApplyRequest? request, CancellationToken cancellationToken)
    {
        if (request?.Preview == null || string.IsNullOrWhiteSpace(request.Fingerprint))
        {
            return BadRequest(new { error = "A reviewed preview is required before applying a merge." });
        }

        try
        {
            var result = await _service.ApplyAsync(request.Preview, request.Fingerprint, cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogInformation(ex, "Album merge rejected for artist {ArtistId}", request.Preview.ArtistId);
            return Conflict(new { error = ex.Message });
        }
    }

    [HttpPost("{operationId}/retry-enhancement")]
    public async Task<IActionResult> RetryEnhancement(string operationId, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.RetryEnhancementAsync(operationId, cancellationToken));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpPost("{operationId}/recover")]
    public async Task<IActionResult> Recover(string operationId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _service.RecoverAsync(operationId, cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogInformation(ex, "Album merge recovery rejected for operation {OperationId}", operationId);
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("operations/{operationId}")]
    public async Task<IActionResult> GetOperation(string operationId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _service.GetOperationAsync(operationId, cancellationToken);
            return result == null
                ? NotFound(new { error = "Merge operation not found." })
                : Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
