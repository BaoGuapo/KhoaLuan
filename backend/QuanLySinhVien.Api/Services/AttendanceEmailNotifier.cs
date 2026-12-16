using Microsoft.EntityFrameworkCore;
using QuanLySinhVien.Api.Data;
using QuanLySinhVien.Api.Models.Entities;

namespace QuanLySinhVien.Api.Services;

/// <summary>Soạn nội dung các thư gửi cho sinh viên và lấy địa chỉ người nhận.</summary>
public sealed class AttendanceEmailNotifier(AppDbContext db, IEmailSender email)
{
    /// <summary>
    /// Thư báo có thông báo mới. Thông báo gắn với một lớp học phần chỉ gửi cho sinh viên lớp đó,
    /// thông báo chung gửi cho mọi sinh viên còn hoạt động.
    /// </summary>
    public async Task NotifyAnnouncementAsync(ThongBao notice, CancellationToken ct)
    {
        var recipients = notice.MaLopHocPhan is { Length: > 0 } maLopHocPhan
            ? await db.DanhSachSinhVienLops.AsNoTracking()
                .Where(x => x.MaLopHocPhan == maLopHocPhan && x.SinhVien.Email != null)
                .Select(x => x.SinhVien.Email!)
                .ToListAsync(ct)
            : await db.SinhViens.AsNoTracking()
                .Where(x => x.Email != null && x.TrangThaiTaiKhoan)
                .Select(x => x.Email!)
                .ToListAsync(ct);
        if (recipients.Count == 0) return;

        var phamVi = notice.MaLopHocPhan is { Length: > 0 } code ? $"Lớp học phần: {code}" : "Thông báo chung";
        email.Queue(new EmailMessage(recipients, $"[Thông báo] {notice.TieuDe}",
            $"""
             {notice.TieuDe}

             {phamVi}
             Hiệu lực từ: {notice.HieuLucTuUtc.AddHours(7):dd/MM/yyyy HH:mm}

             {notice.NoiDung}

             --
             Thư tự động từ hệ thống quản lý sinh viên. Vui lòng không trả lời thư này.
             """));
    }

    /// <summary>
    /// Thư chuyên cần. Gửi cho sinh viên vừa bị nâng mức cảnh báo sau khi chốt điểm danh
    /// (không gửi lặp mỗi buổi), và cho sinh viên vừa được hạ mức sau khi điều chỉnh điểm danh
    /// (ví dụ được gỡ cấm thi), kèm lý do điều chỉnh nếu có.
    /// </summary>
    public async Task NotifyAttendanceWarningsAsync(
        string maLopHocPhan,
        IReadOnlyCollection<(string MaSinhVien, string MucCu, string MucMoi, int SoBuoiVang)> changes,
        CancellationToken ct,
        string? lyDoDieuChinh = null)
    {
        var changed = changes.Where(x => Rank(x.MucMoi) != Rank(x.MucCu)).ToList();
        if (changed.Count == 0) return;

        var codes = changed.Select(x => x.MaSinhVien).ToList();
        var students = await db.SinhViens.AsNoTracking()
            .Where(x => codes.Contains(x.MaSinhVien) && x.Email != null)
            .Select(x => new { x.MaSinhVien, x.HoTen, Email = x.Email! })
            .ToListAsync(ct);
        var courseName = await db.LopHocPhans.AsNoTracking()
            .Where(x => x.MaLopHocPhan == maLopHocPhan)
            .Select(x => x.MonHoc.TenMonHoc)
            .SingleOrDefaultAsync(ct) ?? maLopHocPhan;

        foreach (var student in students)
        {
            var change = changed.Single(x => x.MaSinhVien == student.MaSinhVien);
            // Gửi riêng từng sinh viên vì nội dung chứa số buổi vắng của chính họ.
            var (subject, body) = ComposeWarningEmail(student.HoTen, student.MaSinhVien, maLopHocPhan, courseName,
                change.MucCu, change.MucMoi, change.SoBuoiVang, lyDoDieuChinh);
            email.Queue(new EmailMessage([student.Email], subject, body));
        }
    }

    /// <summary>Soạn tiêu đề và nội dung thư khi mức chuyên cần của một sinh viên thay đổi.</summary>
    public static (string Subject, string Body) ComposeWarningEmail(
        string hoTen, string maSinhVien, string maLopHocPhan, string courseName,
        string mucCu, string mucMoi, int soBuoiVang, string? lyDoDieuChinh)
    {
        var giam = Rank(mucMoi) < Rank(mucCu);
        string subject, loiNhan;
        if (!giam)
        {
            subject = mucMoi == "CamThi"
                ? $"[Cấm thi] {courseName} — {maLopHocPhan}"
                : $"[Cảnh báo chuyên cần] {courseName} — {maLopHocPhan}";
            loiNhan = mucMoi == "CamThi"
                ? "Bạn đã vượt số buổi vắng cho phép và không đủ điều kiện dự thi học phần này. Liên hệ giảng viên hoặc phòng đào tạo nếu có lý do chính đáng."
                : "Bạn cần hạn chế vắng mặt ở các buổi còn lại để đủ điều kiện dự thi.";
        }
        else
        {
            subject = mucCu == "CamThi"
                ? $"[Đã gỡ cấm thi] {courseName} — {maLopHocPhan}"
                : $"[Cập nhật chuyên cần] {courseName} — {maLopHocPhan}";
            loiNhan = mucCu == "CamThi"
                ? "Điểm danh của bạn đã được điều chỉnh. Bạn không còn bị cấm thi và đủ điều kiện dự thi học phần này."
                : "Điểm danh của bạn đã được điều chỉnh. Bạn không còn bị cảnh báo chuyên cần ở học phần này.";
            if (mucMoi == "CanhBao")
                loiNhan += " Lưu ý: bạn vẫn đang ở mức cảnh báo chuyên cần, cần hạn chế vắng mặt ở các buổi còn lại.";
        }

        var lyDo = giam && !string.IsNullOrWhiteSpace(lyDoDieuChinh)
            ? $"\nLý do điều chỉnh: {lyDoDieuChinh.Trim()}"
            : "";
        var tinhTrang = giam ? $"{Describe(mucCu)} → {Describe(mucMoi)}" : Describe(mucMoi);
        var body = $"""
             Chào {hoTen} ({maSinhVien}),

             Lớp học phần {maLopHocPhan} — {courseName}
             Số buổi vắng: {soBuoiVang}
             Tình trạng: {tinhTrang}{lyDo}

             {loiNhan}

             --
             Thư tự động từ hệ thống quản lý sinh viên. Vui lòng không trả lời thư này.
             """;
        return (subject, body);
    }

    private static int Rank(string? level) => level switch
    {
        "CamThi" => 2,
        "CanhBao" => 1,
        _ => 0
    };

    private static string Describe(string level) => level switch
    {
        "CamThi" => "Cấm thi",
        "CanhBao" => "Cảnh báo chuyên cần",
        _ => "Bình thường"
    };
}
