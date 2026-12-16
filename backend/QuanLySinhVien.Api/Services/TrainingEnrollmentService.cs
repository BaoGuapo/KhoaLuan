using System.Data;
using Microsoft.EntityFrameworkCore;
using QuanLySinhVien.Api.Data;
using QuanLySinhVien.Api.Models.Entities;

namespace QuanLySinhVien.Api.Services;

public sealed record EnrollmentResult(int StatusCode, string Message);
public sealed class TrainingEnrollmentService(AppDbContext db)
{
    public async Task<EnrollmentResult> EnrollAsync(string studentCode, string classCode, CancellationToken ct, string? registrationType = null) =>
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var student = await db.SinhViens.AsNoTracking().SingleOrDefaultAsync(x => x.MaSinhVien == studentCode && x.TrangThaiTaiKhoan, ct);
            if (student is null) return new EnrollmentResult(404, "Không tìm thấy sinh viên đang hoạt động.");
            var course = await db.LopHocPhans.AsNoTracking().Include(x => x.MonHoc).SingleOrDefaultAsync(x => x.MaLopHocPhan == classCode, ct);
            if (course is null) return new EnrollmentResult(404, "Không tìm thấy lớp học phần.");
            if (course.TrangThai != "0") return new EnrollmentResult(409, "Lớp chưa mở đăng ký.");
            if (!await db.LichHocs.AnyAsync(x => x.MaLopHocPhan == classCode, ct)) return new EnrollmentResult(409, "Lớp chưa có lịch học.");
            var rules = await StudentRegistrationRules.LoadAsync(db, studentCode, ct);
            var type = registrationType ?? rules.Classify(course.MaMonHoc, course.MaHocKy);
            if (rules.Block(course, type, selfRegistration: registrationType is not null) is string blocked) return new EnrollmentResult(409, blocked);
            var planned = await db.LopHocPhanDuKiens.AsNoTracking().Include(x => x.ApDung).ThenInclude(x => x.KeHoach)
                .SingleOrDefaultAsync(x => x.MaLopHocPhan == classCode, ct);
            if (planned is not null)
            {
                var plan = planned.ApDung.KeHoach;
                var majorCode = plan.MaNganh; var intakeCode = plan.MaKhoa;
                var majorName = await db.Database.SqlQuery<string>($"SELECT tenNganh AS Value FROM NganhHoc WHERE maNganh={majorCode}").FirstOrDefaultAsync(ct);
                var intakeYear = await db.Database.SqlQuery<int>($"SELECT namBatDau AS Value FROM KhoaTuyenSinh WHERE maKhoa={intakeCode}").FirstOrDefaultAsync(ct);
                if ((!Equal(student.Nganh, majorCode) && !Equal(student.Nganh, majorName)) ||
                    (!Equal(student.KhoaHoc, intakeCode) && !Equal(student.KhoaHoc, intakeYear.ToString())))
                    return new EnrollmentResult(409, "Lớp không thuộc chương trình của ngành/khóa tuyển sinh trong hồ sơ sinh viên.");
            }
            if (await db.DanhSachSinhVienLops.AnyAsync(x => x.MaSinhVien == studentCode && x.LopHocPhan.MaHocKy == course.MaHocKy && x.LopHocPhan.MaMonHoc == course.MaMonHoc, ct))
                return new EnrollmentResult(409, "Bạn đã đăng ký một lớp của môn này trong cùng học kỳ.");
            if (await db.DanhSachSinhVienLops.CountAsync(x => x.MaLopHocPhan == classCode, ct) >= course.SiSoToiDa)
                return new EnrollmentResult(409, "Lớp đã đủ sĩ số.");
            var schedules = await db.LichHocs.AsNoTracking().Where(x => x.MaLopHocPhan == classCode).ToListAsync(ct);
            foreach (var schedule in schedules)
                if (await db.LichHocs.AnyAsync(x => x.LopHocPhan.MaHocKy == course.MaHocKy && x.ThuTrongTuan == schedule.ThuTrongTuan &&
                    x.TietBatDau <= schedule.TietKetThuc && schedule.TietBatDau <= x.TietKetThuc &&
                    x.LopHocPhan.DanhSachSinhVien.Any(s => s.MaSinhVien == studentCode), ct))
                    return new EnrollmentResult(409, "Lịch học trùng lớp bạn đã đăng ký.");
            db.DanhSachSinhVienLops.Add(new DanhSachSinhVienLop { MaSinhVien = studentCode, MaLopHocPhan = classCode, LoaiDangKy = type, ThoiGianDangKy = DateTime.UtcNow, TrangThaiCanhBao = "0" });
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return new EnrollmentResult(200, "Đăng ký học phần thành công.");
        });
    /// <summary>
    /// Sinh viên tự hủy lớp đã đăng ký: chỉ trong lúc đợt đăng ký của học kỳ đó còn mở, không áp dụng cho
    /// học kỳ đầu (nhà trường xếp lớp) và không hủy được khi lớp đã có kết quả điểm danh của sinh viên.
    /// </summary>
    public async Task<EnrollmentResult> CancelAsync(string studentCode, string classCode, CancellationToken ct) =>
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var enrollment = await db.DanhSachSinhVienLops.Include(x => x.LopHocPhan)
                .SingleOrDefaultAsync(x => x.MaSinhVien == studentCode && x.MaLopHocPhan == classCode, ct);
            if (enrollment is null) return new EnrollmentResult(404, "Bạn chưa đăng ký lớp học phần này.");
            var rules = await StudentRegistrationRules.LoadAsync(db, studentCode, ct);
            if (!rules.Windows.Any(x => x.MaHocKy == enrollment.LopHocPhan.MaHocKy && rules.IsOpen(x)))
                return new EnrollmentResult(409, "Đợt đăng ký của học kỳ này đã đóng, không thể hủy học phần. Vui lòng liên hệ phòng đào tạo.");
            if (rules.Profile?.LaHocKyDau == true)
                return new EnrollmentResult(409, "Học phần học kỳ đầu do nhà trường xếp, sinh viên không tự hủy.");
            if (await StartedClassCodes(db, rules.Today).AnyAsync(x => x == classCode, ct))
                return new EnrollmentResult(409, "Học phần đã bắt đầu học, không thể hủy đăng ký. Vui lòng liên hệ phòng đào tạo.");
            if (await db.ChiTietDiemDanhs.AnyAsync(x => x.MaSinhVien == studentCode && x.BuoiHoc.LichHoc.MaLopHocPhan == classCode, ct))
                return new EnrollmentResult(409, "Lớp đã có kết quả điểm danh của bạn, không thể hủy học phần.");
            db.DanhSachSinhVienLops.Remove(enrollment);
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return new EnrollmentResult(200, "Đã hủy học phần.");
        });
    /// <summary>
    /// Lớp học phần đã bắt đầu học tính đến hết ngày <paramref name="today"/> (giờ Việt Nam):
    /// học kỳ của lớp đã khai giảng, hoặc lớp đã có buổi học diễn ra. Lớp như vậy không được tự hủy.
    /// </summary>
    public static IQueryable<string> StartedClassCodes(AppDbContext db, DateTime today)
    {
        var tomorrow = today.Date.AddDays(1);
        return db.LopHocPhans.Where(x =>
                db.HocKys.Any(h => h.MaHocKy == x.MaHocKy && h.NgayBatDau != null && h.NgayBatDau < tomorrow)
                || x.LichHocs.Any(l => l.BuoiHocs.Any(b => b.NgayHocCuThe < tomorrow)))
            .Select(x => x.MaLopHocPhan);
    }

    public static DateTime VietnamToday(DateTime utcNow) =>
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(utcNow, "SE Asia Standard Time").Date;

    private static bool Equal(string? left, string? right) => !string.IsNullOrWhiteSpace(right) && string.Equals(left?.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
}
