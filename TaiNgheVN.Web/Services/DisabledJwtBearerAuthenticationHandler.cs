using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Fail-closed authentication handler registered under the "Bearer" scheme when
/// <c>Jwt:Key</c> is missing or shorter than 32 characters (ISSUE-AUTH-007).
/// It never accepts a token; [Authorize(AuthenticationSchemes = "Bearer")] endpoints
/// receive the same informative 503 JSON response as /api/auth/token instead of
/// throwing "No authentication handler is registered for the scheme 'Bearer'" (500).
/// </summary>
public sealed class DisabledJwtBearerAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "Bearer";

    public DisabledJwtBearerAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        => Task.FromResult(AuthenticateResult.Fail(JwtService.NotConfiguredMessage));

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        Response.ContentType = "application/json; charset=utf-8";
        await Response.WriteAsJsonAsync(new
        {
            success = false,
            message = JwtService.NotConfiguredMessage
        });
    }
}
