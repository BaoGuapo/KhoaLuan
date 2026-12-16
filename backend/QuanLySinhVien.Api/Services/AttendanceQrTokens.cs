using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace QuanLySinhVien.Api.Services;

public sealed record AttendanceQrPayload(Guid SessionId, string SessionStamp, DateTime ExpiresAtUtc);
public sealed class AttendanceQrTokens(IDataProtectionProvider protection)
{
    /// <summary>Mỗi mã QR có hiệu lực đúng 15 giây kể từ lúc cấp; màn hình giảng viên đổi mã khi hết hạn.</summary>
    public const int LifetimeSeconds = 15;
    private readonly IDataProtector _protector = protection.CreateProtector("EduFace.AttendanceQR.v1");
    public string Issue(Guid sessionId, string stamp, DateTime expires) =>
        "eduface:attendance:" + _protector.Protect(JsonSerializer.Serialize(new AttendanceQrPayload(sessionId, stamp, expires)));
    public AttendanceQrPayload? Read(string token, DateTime now)
    {
        try
        {
            const string prefix = "eduface:attendance:";
            if (string.IsNullOrEmpty(token) || token.Length > 4096 || !token.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var value = JsonSerializer.Deserialize<AttendanceQrPayload>(_protector.Unprotect(token[prefix.Length..]));
            return value is not null && value.ExpiresAtUtc > now && value.ExpiresAtUtc <= now.AddSeconds(LifetimeSeconds) ? value : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException or FormatException) { return null; }
    }
}
