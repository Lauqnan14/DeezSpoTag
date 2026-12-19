using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

namespace DeezSpoTag.Web.Controllers.Api;

[ApiController]
[LocalApiAuthorize]
[Route("api/apple-music/account")]
[Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryToken]
public sealed class AppleMusicAccountApiController : ControllerBase
{
    private readonly AppleMusicAccountService _accountService;
    private readonly ILogger<AppleMusicAccountApiController> _logger;

    public AppleMusicAccountApiController(
        AppleMusicAccountService accountService,
        ILogger<AppleMusicAccountApiController> logger)
    {
        _accountService = accountService;
        _logger = logger;
    }

    [HttpGet("status")]
    public IActionResult Status()
    {
        var gate = EnsureAccountAccess();
        if (gate != null)
        {
            return gate;
        }

        return Ok(ToResponse(_accountService.GetStatus()));
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] AppleAccountLoginRequest payload, CancellationToken cancellationToken)
    {
        var gate = EnsureAccountAccess();
        if (gate != null)
        {
            return gate;
        }

        try
        {
            var status = await _accountService.StartLoginAsync(payload.Email, payload.Password, cancellationToken);
            return Ok(ToResponse(status));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Apple Music login failed.");
            return StatusCode(500, "Apple Music login failed.");
        }
    }

    [HttpPost("2fa")]
    public async Task<IActionResult> SubmitTwoFactor([FromBody] AppleAccountTwoFactorRequest payload, CancellationToken cancellationToken)
    {
        var gate = EnsureAccountAccess();
        if (gate != null)
        {
            return gate;
        }

        try
        {
            var status = await _accountService.SubmitTwoFactorAsync(payload.Code, cancellationToken);
            return Ok(ToResponse(status));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Apple Music 2FA failed.");
            return StatusCode(500, "Apple Music 2FA failed.");
        }
    }

    private object ToResponse(AppleMusicAccountStatusSnapshot status)
    {
        var diagnostics = _accountService.GetDiagnostics();
        return new
        {
            status = status.Status,
            message = status.Message,
            email = status.Email,
            needsTwoFactor = status.NeedsTwoFactor,
            signedIn = status.SessionReady,
            storefront = diagnostics.Storefront,
            hasApiToken = diagnostics.HasApiToken,
            hasMediaUserToken = diagnostics.HasMediaUserToken
        };
    }

    public sealed class AppleAccountLoginRequest
    {
        [Required]
        public string Email { get; set; } = string.Empty;

        [Required]
        public string Password { get; set; } = string.Empty;
    }

    public sealed class AppleAccountTwoFactorRequest
    {
        [Required]
        public string Code { get; set; } = string.Empty;
    }

    private UnauthorizedObjectResult? EnsureAccountAccess()
    {
        if (LocalApiAccess.IsAllowed(HttpContext))
        {
            return null;
        }

        return Unauthorized("Authentication required.");
    }
}
