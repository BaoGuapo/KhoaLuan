using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using QuanLySinhVien.Api.Contracts.Auth;
using QuanLySinhVien.Api.Contracts.Faces;
using QuanLySinhVien.Api.Models.Entities;
using QuanLySinhVien.Api.Services;

namespace QuanLySinhVien.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(IAuthService authService) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var response = await authService.LoginAsync(request, cancellationToken);
        return response is null ? Unauthorized(new { message = "Invalid credentials." }) : Ok(response);
    }

    /// <summary>
    /// API cũ nhận vector tính ở trình duyệt, không kiểm tra người thật nên ảnh tĩnh vẫn qua được.
    /// Dùng <c>POST api/v1/qr-diem-danh/dang-nhap/thu-thach</c> và <c>dang-nhap/xac-minh</c>.
    /// </summary>
    [Authorize(Roles = RoleNames.SinhVien)]
    [HttpPost("verify-face")]
    public IActionResult VerifyFace() => StatusCode(410, new { code = "LiveVerificationRequired",
        message = "Xác thực khuôn mặt cần chụp trực tiếp và kiểm tra người thật. Hãy tải lại trang đăng nhập." });

    [Authorize]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        return await authService.ChangePasswordAsync(userId, request, cancellationToken)
            ? NoContent()
            : BadRequest(new { message = "Current password is invalid." });
    }

    [AllowAnonymous]
    [HttpPost("refresh-token")]
    public async Task<ActionResult<AuthResponse>> RefreshToken(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        var response = await authService.RefreshAsync(request.RefreshToken, cancellationToken);
        return response is null ? Unauthorized(new { message = "Refresh token is invalid or expired." }) : Ok(response);
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        await authService.LogoutAsync(userId, request.RefreshToken, cancellationToken);
        return NoContent();
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
