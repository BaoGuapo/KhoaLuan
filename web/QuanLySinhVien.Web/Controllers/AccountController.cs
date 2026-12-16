using System.Security.Claims;
using System.Text.Json;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QuanLySinhVien.Web.Models;
using QuanLySinhVien.Web.Services;

namespace QuanLySinhVien.Web.Controllers;

[Route("tai-khoan")]
public sealed class AccountController(IAuthApiClient authApi, IFaceRecognitionApiClient faces, IHttpClientFactory clients, IConfiguration configuration) : Controller
{
    public const string MustChangePasswordClaim = "must_change_password";
    private const string PendingFaceAccessToken = "PendingFaceAccessToken";
    private const string PendingFaceRefreshToken = "PendingFaceRefreshToken";
    private const string PendingFaceUserName = "PendingFaceUserName";
    private const string PendingFaceFullName = "PendingFaceFullName";
    private const string PendingFaceExpiresAt = "PendingFaceExpiresAt";
    private const string PendingFaceStartedAt = "PendingFaceStartedAt";
    private const string PendingFaceRememberMe = "PendingFaceRememberMe";
    private const string PendingFaceReturnUrl = "PendingFaceReturnUrl";

    [AllowAnonymous, HttpGet("dang-nhap")]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            if (!string.IsNullOrWhiteSpace(HttpContext.Session.GetString("AccessToken")))
                return RedirectToAction("Index", "Home");
            await SignOutLocalAsync();
        }
        ClearPendingFace();
        ViewData["ReturnUrl"] = returnUrl;
        return View(new LoginViewModel());
    }

    [AllowAnonymous, HttpPost("dang-nhap"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl, CancellationToken ct)
    {
        ViewData["ReturnUrl"] = returnUrl;
        if (!ModelState.IsValid) return View(model);

        AuthApiResponse? auth;
        try { auth = await authApi.LoginAsync(model, ct); }
        catch (HttpRequestException)
        {
            ModelState.AddModelError(string.Empty, "Không thể kết nối đến backend API.");
            return View(model);
        }
        if (auth is null)
        {
            ModelState.AddModelError(string.Empty, "Mã sinh viên, mã giảng viên hoặc mật khẩu không đúng.");
            return View(model);
        }

        // FaceLogin:Enabled = false (mặc định) thì sinh viên đăng nhập bằng mật khẩu như mọi vai trò khác;
        // khuôn mặt vẫn được kiểm tra khi đăng ký hồ sơ và mỗi lần quét QR điểm danh.
        if (configuration.GetValue("FaceLogin:Enabled", false) && !auth.MustChangePassword && auth.Roles.Contains(RoleNames.SinhVien))
        {
            ApiResult<FaceProfileMetadataModel> profile;
            try { profile = await faces.GetMyProfileAsync(auth.AccessToken, ct); }
            catch (HttpRequestException)
            {
                ModelState.AddModelError(string.Empty, "Không thể kiểm tra hồ sơ khuôn mặt. Hãy thử lại.");
                return View(model);
            }
            catch (TaskCanceledException)
            {
                ModelState.AddModelError(string.Empty, "Backend phản hồi quá chậm. Hãy thử lại.");
                return View(model);
            }
            if (!profile.Succeeded || profile.Value is null)
            {
                ModelState.AddModelError(string.Empty, profile.Error ?? "Không thể kiểm tra hồ sơ khuôn mặt.");
                return View(model);
            }
            if (profile.Value.DaDangKy)
            {
                ClearPendingFace();
                HttpContext.Session.SetString(PendingFaceAccessToken, auth.AccessToken);
                HttpContext.Session.SetString(PendingFaceRefreshToken, auth.RefreshToken);
                HttpContext.Session.SetString(PendingFaceUserName, auth.UserName);
                HttpContext.Session.SetString(PendingFaceFullName, auth.FullName);
                HttpContext.Session.SetString(PendingFaceExpiresAt, auth.AccessTokenExpiresAtUtc.ToString("O"));
                HttpContext.Session.SetString(PendingFaceStartedAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
                HttpContext.Session.SetString(PendingFaceRememberMe, model.RememberMe ? "1" : "0");
                HttpContext.Session.SetString(PendingFaceReturnUrl, Url.IsLocalUrl(returnUrl) ? returnUrl! : "/");
                return RedirectToAction(nameof(VerifyFace));
            }
        }

        await SignInLocalAsync(auth, model.RememberMe);
        if (auth.MustChangePassword)
        {
            TempData["PasswordChangeRequired"] = "Đây là lần đăng nhập đầu tiên. Vui lòng đổi mật khẩu tạm trước khi tiếp tục.";
            return RedirectToAction(nameof(ChangePassword));
        }
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : "/");
    }

    [AllowAnonymous, HttpGet("xac-thuc-khuon-mat")]
    public IActionResult VerifyFace()
    {
        if (!HasValidPendingFace())
        {
            ClearPendingFace();
            TempData["Error"] = "Phiên xác thực khuôn mặt đã hết hạn. Vui lòng đăng nhập lại.";
            return RedirectToAction(nameof(Login));
        }
        return View(new FaceVerificationViewModel
        {
            MaDangNhap = HttpContext.Session.GetString(PendingFaceUserName) ?? string.Empty
        });
    }

    /// <summary>
    /// Bước khuôn mặt của đăng nhập: trình duyệt chỉ gửi ảnh camera, backend tự kiểm tra người thật
    /// (MiniFASNetV2), động tác quay đầu và đối chiếu 1:1. Token đăng nhập tạm vẫn giữ ở session server.
    /// </summary>
    [AllowAnonymous, HttpPost("xac-thuc-khuon-mat/api/{operation}"), ValidateAntiForgeryToken, RequestSizeLimit(4_500_000)]
    public async Task<IActionResult> VerifyFaceApi(string operation, [FromBody] JsonElement body, CancellationToken ct)
    {
        var path = operation switch { "challenge" => "dang-nhap/thu-thach", "guidance" => "huong-dan", "verify" => "dang-nhap/xac-minh", _ => null };
        if (path is null) return BadRequest();
        if (!HasValidPendingFace())
        {
            ClearPendingFace();
            return Unauthorized(new { message = "Phiên xác thực khuôn mặt đã hết hạn. Vui lòng đăng nhập lại.", redirect = Url.Action(nameof(Login)) });
        }
        var token = HttpContext.Session.GetString(PendingFaceAccessToken)!;
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/qr-diem-danh/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent(body.ValueKind == JsonValueKind.Undefined ? "{}" : body.GetRawText(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await clients.CreateClient("Attendance").SendAsync(request, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        { return StatusCode(503, new { message = "Không thể kết nối dịch vụ xác thực khuôn mặt. Vui lòng thử lại." }); }
        using (response)
        {
            Response.Headers.CacheControl = "no-store";
            if (operation != "verify" || !response.IsSuccessStatusCode)
                return new ContentResult { StatusCode = (int)response.StatusCode, ContentType = "application/json; charset=utf-8",
                    Content = await response.Content.ReadAsStringAsync(ct) };
        }

        var auth = new AuthApiResponse(
            token,
            HttpContext.Session.GetString(PendingFaceRefreshToken)!,
            DateTimeOffset.Parse(HttpContext.Session.GetString(PendingFaceExpiresAt)!, CultureInfo.InvariantCulture).UtcDateTime,
            HttpContext.Session.GetString(PendingFaceUserName) ?? string.Empty,
            HttpContext.Session.GetString(PendingFaceFullName) ?? string.Empty,
            [RoleNames.SinhVien],
            false);
        var rememberMe = HttpContext.Session.GetString(PendingFaceRememberMe) == "1";
        var returnUrl = HttpContext.Session.GetString(PendingFaceReturnUrl);
        ClearPendingFace();
        await SignInLocalAsync(auth, rememberMe);
        TempData["Success"] = "Xác thực khuôn mặt thành công. Bạn đã đăng nhập.";
        return Ok(new { redirect = Url.IsLocalUrl(returnUrl) ? returnUrl : "/" });
    }

    private async Task SignInLocalAsync(AuthApiResponse auth, bool rememberMe)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, auth.UserName) };
        if (!string.IsNullOrWhiteSpace(auth.FullName))
            claims.Add(new Claim(UserDisplay.FullNameClaim, auth.FullName));
        claims.AddRange(auth.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.Add(new Claim(MustChangePasswordClaim, auth.MustChangePassword.ToString().ToLowerInvariant()));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
            new AuthenticationProperties { IsPersistent = rememberMe, ExpiresUtc = auth.AccessTokenExpiresAtUtc });
        HttpContext.Session.SetString("AccessToken", auth.AccessToken);
        HttpContext.Session.SetString("RefreshToken", auth.RefreshToken);
    }

    private bool HasValidPendingFace()
    {
        var session = HttpContext.Session;
        return !string.IsNullOrWhiteSpace(session.GetString(PendingFaceAccessToken))
            && !string.IsNullOrWhiteSpace(session.GetString(PendingFaceRefreshToken))
            && !string.IsNullOrWhiteSpace(session.GetString(PendingFaceUserName))
            && DateTimeOffset.TryParse(session.GetString(PendingFaceExpiresAt), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var expiresAt)
            && expiresAt > DateTimeOffset.UtcNow
            && long.TryParse(session.GetString(PendingFaceStartedAt), out var startedAt)
            && startedAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - startedAt < 5 * 60;
    }

    private void ClearPendingFace()
    {
        var session = HttpContext.Session;
        foreach (var key in new[] { PendingFaceAccessToken, PendingFaceRefreshToken, PendingFaceUserName, PendingFaceFullName,
                     PendingFaceExpiresAt, PendingFaceStartedAt, PendingFaceRememberMe, PendingFaceReturnUrl })
            session.Remove(key);
    }

    [Authorize, HttpGet("doi-mat-khau")]
    public IActionResult ChangePassword() => View(new ChangePasswordViewModel());

    [Authorize, HttpPost("doi-mat-khau"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View(model);
        var token = HttpContext.Session.GetString("AccessToken");
        if (string.IsNullOrWhiteSpace(token)) return RedirectToAction(nameof(Login));
        if (!await authApi.ChangePasswordAsync(token, model, ct))
        {
            ModelState.AddModelError(string.Empty, "Mật khẩu hiện tại không đúng hoặc phiên đăng nhập đã hết hạn.");
            return View(model);
        }
        TempData["Success"] = "Đổi mật khẩu thành công. Vui lòng đăng nhập lại.";
        await SignOutLocalAsync();
        return RedirectToAction(nameof(Login));
    }

    [Authorize, HttpPost("dang-xuat"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var accessToken = HttpContext.Session.GetString("AccessToken");
        var refreshToken = HttpContext.Session.GetString("RefreshToken");
        if (!string.IsNullOrWhiteSpace(accessToken) && !string.IsNullOrWhiteSpace(refreshToken))
        {
            try { await authApi.LogoutAsync(accessToken, refreshToken, ct); } catch (HttpRequestException) { }
        }
        await SignOutLocalAsync();
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous, HttpGet("tu-choi-truy-cap")]
    public IActionResult AccessDenied() => View();

    private async Task SignOutLocalAsync()
    {
        HttpContext.Session.Clear();
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
