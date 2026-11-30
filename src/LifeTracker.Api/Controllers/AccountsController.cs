using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LifeTracker.Api.Controllers;

[ApiController]
[Authorize]
public abstract class ApiControllerBase : ControllerBase
{
    protected Guid UserId => Guid.Parse(User.FindFirst("sub")!.Value);
    protected Guid DeviceId => Guid.Parse(User.FindFirst("device")!.Value);
    protected Guid SessionId => Guid.Parse(User.FindFirst("sid")!.Value);
}

[Route("api/v1/auth")]
[EnableRateLimiting("auth")]
public sealed class AuthController(AccountsService accounts) : ApiControllerBase
{
    [AllowAnonymous, HttpPost("register")]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken ct)
    {
        await accounts.RegisterAsync(request, ct);
        return Accepted(ApiResponse<object?>.Ok(null));
    }

    [AllowAnonymous, HttpPost("login")]
    public async Task<ApiResponse<TokenPair>> Login(LoginRequest request, CancellationToken ct) =>
        ApiResponse<TokenPair>.Ok(await accounts.LoginAsync(request, ct));

    [AllowAnonymous, HttpPost("refresh")]
    public async Task<ApiResponse<TokenPair>> Refresh(TokenRequest request, CancellationToken ct) =>
        ApiResponse<TokenPair>.Ok(await accounts.RefreshAsync(request.Token, ct));

    [AllowAnonymous, HttpPost("request-verification")]
    public async Task<IActionResult> RequestVerification(EmailRequest request, CancellationToken ct)
    {
        await accounts.RequestEmailAsync(request.Email, AccountTokenPurpose.VerifyEmail, ct);
        return Accepted(ApiResponse<object?>.Ok(null));
    }

    [AllowAnonymous, HttpPost("verify-email")]
    public async Task<IActionResult> VerifyEmail(TokenRequest request, CancellationToken ct)
    {
        await accounts.RedeemEmailAsync(request.Token, AccountTokenPurpose.VerifyEmail, null, ct);
        return NoContent();
    }

    [AllowAnonymous, HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword(EmailRequest request, CancellationToken ct)
    {
        await accounts.RequestEmailAsync(request.Email, AccountTokenPurpose.ResetPassword, ct);
        return Accepted(ApiResponse<object?>.Ok(null));
    }

    [AllowAnonymous, HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken ct)
    {
        await accounts.RedeemEmailAsync(request.Token, AccountTokenPurpose.ResetPassword, request.NewPassword, ct);
        return NoContent();
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await accounts.LogoutAsync(UserId, SessionId, ct);
        return NoContent();
    }

    [HttpPost("logout-all")]
    public async Task<IActionResult> LogoutAll(CancellationToken ct)
    {
        await accounts.LogoutAsync(UserId, null, ct);
        return NoContent();
    }

    [HttpGet("sessions")]
    public async Task<ApiResponse<List<SessionView>>> Sessions(CancellationToken ct) =>
        ApiResponse<List<SessionView>>.Ok(await accounts.SessionsAsync(UserId, ct));

    [HttpDelete("sessions/{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        await accounts.LogoutAsync(UserId, id, ct);
        return NoContent();
    }
}

[Route("api/v1/users")]
public sealed class UsersController(AccountsService accounts) : ApiControllerBase
{
    [HttpGet("me")]
    public async Task<ApiResponse<Profile>> Me(CancellationToken ct) =>
        ApiResponse<Profile>.Ok(await accounts.GetProfileAsync(UserId, ct));

    [HttpPut("me")]
    public async Task<ApiResponse<Profile>> Update(UpdateProfileRequest request, CancellationToken ct) =>
        ApiResponse<Profile>.Ok(await accounts.UpdateProfileAsync(UserId, request, ct));

    [HttpPost("me/change-password")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken ct)
    {
        await accounts.ChangePasswordAsync(UserId, request, ct);
        return NoContent();
    }

    [HttpDelete("me")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Delete(DeleteAccountRequest request, CancellationToken ct)
    {
        await accounts.DeleteAsync(UserId, request.Password, ct);
        return NoContent();
    }
}
