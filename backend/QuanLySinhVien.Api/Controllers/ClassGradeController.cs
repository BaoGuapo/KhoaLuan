using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuanLySinhVien.Api.Contracts.Academic;
using QuanLySinhVien.Api.Data;
using QuanLySinhVien.Api.Models.Entities;
using QuanLySinhVien.Api.Services;

namespace QuanLySinhVien.Api.Controllers;

/// <summary>
/// Giảng viên phụ trách nhập điểm tổng kết thang 10 cho lớp học phần, lưu nháp rồi công bố.
/// Sinh viên chỉ thấy điểm sau khi công bố; đã công bố thì giảng viên không sửa được nữa,
/// chỉ phòng đào tạo (CBQL/Admin) sửa từng sinh viên kèm lý do và được lưu vết.
/// </summary>
[ApiController, Route("api/v1/giang-day/lop/{maLopHocPhan}/diem")]
[Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy + "," + RoleNames.GiangVien)]
public sealed class ClassGradeController(AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ClassGradeSheetResponse>> Get(string maLopHocPhan, CancellationToken ct)
    {
        var lop = await FindClassAsync(maLopHocPhan, ct);
        if (lop is null) return NotFound(new { message = "Không tìm thấy lớp học phần." });
        if (!CanAccess(lop.MaGiangVien)) return Forbid();
        if (lop.MaHocKy is null) return Conflict(new { message = "Lớp học phần chưa gắn học kỳ nên chưa nhập điểm được." });
        return Ok(await BuildSheetAsync(lop, ct));
    }

    [HttpPut]
    public async Task<IActionResult> Save(string maLopHocPhan, SaveClassGradesRequest request, CancellationToken ct)
    {
        var lop = await FindClassAsync(maLopHocPhan, ct);
        if (lop is null) return NotFound(new { message = "Không tìm thấy lớp học phần." });
        if (!CanAccess(lop.MaGiangVien)) return Forbid();
        if (lop.MaHocKy is null) return Conflict(new { message = "Lớp học phần chưa gắn học kỳ nên chưa nhập điểm được." });

        var invalid = request.Diem.FirstOrDefault(x => x.DiemTongKet is { } d && (d < 0 || d > 10 || decimal.Round(d, 1) != d));
        if (invalid is not null)
            return BadRequest(new { message = $"Điểm của sinh viên {invalid.MaSinhVien} phải từ 0 đến 10, lẻ tối đa 0,1." });

        var students = await StudentsAsync(maLopHocPhan, ct);
        var unknown = request.Diem.FirstOrDefault(x => !students.ContainsKey(x.MaSinhVien));
        if (unknown is not null)
            return BadRequest(new { message = $"Sinh viên {unknown.MaSinhVien} không thuộc lớp học phần này." });

        var existing = await Results(lop).ToDictionaryAsync(x => x.MaSinhVien, ct);
        if (existing.Values.Any(x => x.DaCongBo))
            return Conflict(new { message = "Điểm lớp này đã công bố, không thể sửa. Liên hệ phòng đào tạo nếu cần điều chỉnh." });

        var now = DateTime.UtcNow;
        foreach (var entry in request.Diem)
        {
            existing.TryGetValue(entry.MaSinhVien, out var row);
            var camThi = students[entry.MaSinhVien].CamThi;
            if (entry.DiemTongKet is null && !camThi)
            {
                // Xóa điểm nháp khi giảng viên để trống ô.
                if (row is not null) db.KetQuaHocPhans.Remove(row);
                continue;
            }
            if (row is null)
            {
                row = new KetQuaHocPhan { MaSinhVien = entry.MaSinhVien, MaMonHoc = lop.MaMonHoc, MaHocKy = lop.MaHocKy };
                db.KetQuaHocPhans.Add(row);
            }
            row.DiemTongKet = entry.DiemTongKet;
            row.DiemChu = camThi ? "F" : AcademicTranscript.DiemChuTuDiem10(entry.DiemTongKet!.Value);
            row.NguoiNhap = User.Identity?.Name;
            row.NhapLucUtc = now;
        }
        await db.SaveChangesAsync(ct);
        return Ok(new { message = "Đã lưu điểm nháp. Sinh viên chưa thấy điểm cho tới khi công bố." });
    }

    [HttpPost("cong-bo")]
    public async Task<IActionResult> Publish(string maLopHocPhan, CancellationToken ct)
    {
        var lop = await FindClassAsync(maLopHocPhan, ct);
        if (lop is null) return NotFound(new { message = "Không tìm thấy lớp học phần." });
        if (!CanAccess(lop.MaGiangVien)) return Forbid();
        if (lop.MaHocKy is null) return Conflict(new { message = "Lớp học phần chưa gắn học kỳ nên chưa nhập điểm được." });

        var students = await StudentsAsync(maLopHocPhan, ct);
        var rows = await Results(lop).ToListAsync(ct);
        var now = DateTime.UtcNow;
        // Sinh viên cấm thi chưa có dòng điểm thì tạo F để bảng điểm đầy đủ.
        foreach (var (code, _) in students.Where(x => x.Value.CamThi && rows.All(r => r.MaSinhVien != x.Key)))
        {
            var row = new KetQuaHocPhan { MaSinhVien = code, MaMonHoc = lop.MaMonHoc, MaHocKy = lop.MaHocKy, DiemChu = "F",
                NguoiNhap = User.Identity?.Name, NhapLucUtc = now };
            db.KetQuaHocPhans.Add(row);
            rows.Add(row);
        }
        var missing = students.Keys.Where(code => rows.All(r => r.MaSinhVien != code)).ToList();
        if (missing.Count > 0)
            return Conflict(new { message = $"Còn {missing.Count} sinh viên chưa có điểm ({string.Join(", ", missing.Take(5))}{(missing.Count > 5 ? "…" : "")})." });

        foreach (var row in rows) row.DaCongBo = true;
        await db.SaveChangesAsync(ct);
        return Ok(new { message = $"Đã công bố điểm cho {rows.Count} sinh viên." });
    }

    /// <summary>
    /// Phòng đào tạo sửa điểm đã công bố của một sinh viên (ví dụ sau khi gỡ cấm thi hoặc phúc khảo).
    /// Bắt buộc ghi lý do; mỗi lần sửa được lưu vào LichSuSuaDiem. Điểm vẫn ở trạng thái đã công bố.
    /// </summary>
    [HttpPut("sinh-vien/{maSinhVien}/dieu-chinh")]
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
    public async Task<IActionResult> AdjustPublished(string maLopHocPhan, string maSinhVien,
        AdjustPublishedGradeRequest request, CancellationToken ct)
    {
        var loi = KiemTraDieuChinh(request.DiemTongKet, request.LyDo);
        if (loi is not null) return BadRequest(new { message = loi });
        var diem = request.DiemTongKet!.Value;
        var lyDo = request.LyDo!.Trim();

        var lop = await FindClassAsync(maLopHocPhan, ct);
        if (lop is null) return NotFound(new { message = "Không tìm thấy lớp học phần." });
        if (lop.MaHocKy is null) return Conflict(new { message = "Lớp học phần chưa gắn học kỳ nên chưa có điểm." });

        var students = await StudentsAsync(maLopHocPhan, ct);
        if (!students.TryGetValue(maSinhVien, out var student))
            return BadRequest(new { message = $"Sinh viên {maSinhVien} không thuộc lớp học phần này." });
        if (student.CamThi)
            return Conflict(new { code = "CamThi", message = "Sinh viên đang bị cấm thi nên điểm là F. Hãy điều chỉnh điểm danh để gỡ cấm thi trước, rồi mới sửa điểm." });

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var rows = await Results(lop).ToListAsync(ct);
            if (!rows.Any(x => x.DaCongBo))
                return (IActionResult)Conflict(new { code = "ChuaCongBo", message = "Điểm lớp này chưa công bố. Giảng viên phụ trách vẫn tự sửa được trong bảng điểm nháp." });

            var row = rows.SingleOrDefault(x => x.MaSinhVien == maSinhVien);
            var diemChu = AcademicTranscript.DiemChuTuDiem10(diem);
            if (row is not null && row.DiemTongKet == diem && row.DiemChu == diemChu)
                return Conflict(new { code = "NoChange", message = "Điểm mới trùng điểm hiện tại." });

            var history = new LichSuSuaDiem
            {
                MaLopHocPhan = lop.MaLopHocPhan,
                MaSinhVien = maSinhVien,
                MaMonHoc = lop.MaMonHoc,
                MaHocKy = lop.MaHocKy,
                DiemTongKetCu = row?.DiemTongKet,
                DiemChuCu = row?.DiemChu,
                DiemTongKetMoi = diem,
                DiemChuMoi = diemChu,
                LyDo = lyDo,
                NguoiSua = User.Identity?.Name ?? string.Empty,
                SuaLucUtc = DateTime.UtcNow
            };
            if (row is null)
            {
                // Sinh viên vào lớp sau lúc công bố nên chưa có dòng điểm.
                row = new KetQuaHocPhan { MaSinhVien = maSinhVien, MaMonHoc = lop.MaMonHoc, MaHocKy = lop.MaHocKy };
                db.KetQuaHocPhans.Add(row);
            }
            row.DiemTongKet = diem;
            row.DiemChu = diemChu;
            row.DaCongBo = true;
            row.NguoiNhap = history.NguoiSua;
            row.NhapLucUtc = history.SuaLucUtc;
            db.LichSuSuaDiems.Add(history);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Ok(new { message = $"Đã sửa điểm của {maSinhVien}: {FormatDiem(history.DiemTongKetCu, history.DiemChuCu)} → {diem:0.0} ({diemChu})." });
        });
    }

    /// <summary>Các lớp học phần đã công bố điểm, để phòng đào tạo chọn lớp cần sửa điểm.</summary>
    [HttpGet("~/api/v1/giang-day/diem-da-cong-bo")]
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
    public async Task<ActionResult<IReadOnlyCollection<PublishedGradeClassResponse>>> PublishedClasses(CancellationToken ct)
    {
        var items = await db.LopHocPhans.AsNoTracking()
            .Where(l => l.MaHocKy != null && db.KetQuaHocPhans.Any(k => k.DaCongBo && k.MaMonHoc == l.MaMonHoc && k.MaHocKy == l.MaHocKy
                && db.DanhSachSinhVienLops.Any(e => e.MaLopHocPhan == l.MaLopHocPhan && e.MaSinhVien == k.MaSinhVien)))
            .OrderByDescending(l => l.MaHocKy).ThenBy(l => l.MaLopHocPhan)
            .Select(l => new PublishedGradeClassResponse(
                l.MaLopHocPhan,
                l.MaMonHoc,
                l.MonHoc != null ? l.MonHoc.TenMonHoc : l.MaMonHoc,
                l.MaHocKy!,
                db.HocKys.Where(h => h.MaHocKy == l.MaHocKy).Select(h => h.TenHocKy).FirstOrDefault() ?? l.MaHocKy!,
                l.GiangVien != null ? l.GiangVien.HoTen : l.MaGiangVien,
                db.DanhSachSinhVienLops.Count(e => e.MaLopHocPhan == l.MaLopHocPhan),
                db.LichSuSuaDiems.Count(h => h.MaLopHocPhan == l.MaLopHocPhan)))
            .ToListAsync(ct);
        return Ok(items);
    }

    /// <summary>Lịch sử phòng đào tạo sửa điểm đã công bố của lớp, mới nhất trước.</summary>
    [HttpGet("lich-su-sua")]
    public async Task<ActionResult<IReadOnlyCollection<GradeAdjustmentHistoryResponse>>> AdjustmentHistory(
        string maLopHocPhan, CancellationToken ct)
    {
        var lop = await FindClassAsync(maLopHocPhan, ct);
        if (lop is null) return NotFound(new { message = "Không tìm thấy lớp học phần." });
        if (!CanAccess(lop.MaGiangVien)) return Forbid();
        var items = await db.LichSuSuaDiems.AsNoTracking()
            .Where(x => x.MaLopHocPhan == maLopHocPhan)
            .OrderByDescending(x => x.SuaLucUtc)
            .Select(x => new GradeAdjustmentHistoryResponse(x.Id, x.MaSinhVien, x.SinhVien.HoTen,
                x.DiemTongKetCu, x.DiemChuCu, x.DiemTongKetMoi, x.DiemChuMoi, x.LyDo, x.NguoiSua, x.SuaLucUtc))
            .ToListAsync(ct);
        return Ok(items);
    }

    /// <summary>Kiểm tra điểm (0–10, lẻ tối đa 0,1) và lý do (5–500 ký tự) khi sửa điểm đã công bố.</summary>
    public static string? KiemTraDieuChinh(decimal? diem, string? lyDo)
    {
        if (diem is not { } d) return "Cần nhập điểm tổng kết mới.";
        if (d < 0 || d > 10 || decimal.Round(d, 1) != d) return "Điểm phải từ 0 đến 10, lẻ tối đa 0,1.";
        var text = lyDo?.Trim() ?? "";
        if (text.Length < 5) return "Cần ghi lý do sửa điểm (ít nhất 5 ký tự).";
        if (text.Length > 500) return "Lý do sửa điểm tối đa 500 ký tự.";
        return null;
    }

    private static string FormatDiem(decimal? diem, string? chu) =>
        diem is { } d ? $"{d:0.0} ({chu})" : string.IsNullOrEmpty(chu) ? "chưa có" : chu;

    private sealed record ClassInfo(string MaLopHocPhan, string MaMonHoc, string TenMonHoc, string? MaHocKy, string MaGiangVien, string HoTenGiangVien);

    private Task<ClassInfo?> FindClassAsync(string code, CancellationToken ct) =>
        db.LopHocPhans.AsNoTracking()
            .Where(x => x.MaLopHocPhan == code)
            .Select(x => new ClassInfo(x.MaLopHocPhan, x.MaMonHoc, x.MonHoc != null ? x.MonHoc.TenMonHoc : x.MaMonHoc,
                x.MaHocKy, x.MaGiangVien, x.GiangVien != null ? x.GiangVien.HoTen : x.MaGiangVien))
            .SingleOrDefaultAsync(ct);

    private bool CanAccess(string lecturerCode) =>
        User.IsInRole(RoleNames.Admin) || User.IsInRole(RoleNames.CanBoQuanLy)
        || string.Equals(User.Identity?.Name, lecturerCode, StringComparison.OrdinalIgnoreCase);

    private sealed record StudentInfo(string HoTen, bool CamThi, int SoBuoiVang);

    private Task<Dictionary<string, StudentInfo>> StudentsAsync(string code, CancellationToken ct) =>
        db.DanhSachSinhVienLops.AsNoTracking()
            .Where(x => x.MaLopHocPhan == code)
            // Chọn cột trong SQL; bộ chọn của ToDictionaryAsync chạy phía client nên không tự nạp SinhVien.
            .Select(x => new { x.MaSinhVien, x.SinhVien.HoTen, x.TrangThaiCanhBao, x.TongSoBuoiVang })
            .ToDictionaryAsync(x => x.MaSinhVien,
                x => new StudentInfo(x.HoTen, x.TrangThaiCanhBao == "CamThi", x.TongSoBuoiVang), ct);

    private IQueryable<KetQuaHocPhan> Results(ClassInfo lop) =>
        db.KetQuaHocPhans.Where(x => x.MaMonHoc == lop.MaMonHoc && x.MaHocKy == lop.MaHocKy
            && db.DanhSachSinhVienLops.Any(e => e.MaLopHocPhan == lop.MaLopHocPhan && e.MaSinhVien == x.MaSinhVien));

    private async Task<ClassGradeSheetResponse> BuildSheetAsync(ClassInfo lop, CancellationToken ct)
    {
        var students = await StudentsAsync(lop.MaLopHocPhan, ct);
        var results = await Results(lop).AsNoTracking().ToDictionaryAsync(x => x.MaSinhVien, ct);
        var semester = await db.HocKys.AsNoTracking().Where(x => x.MaHocKy == lop.MaHocKy)
            .Select(x => x.TenHocKy).SingleOrDefaultAsync(ct);
        var rows = students.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x =>
        {
            results.TryGetValue(x.Key, out var r);
            return new ClassGradeRowResponse(x.Key, x.Value.HoTen, r?.DiemTongKet,
                x.Value.CamThi ? "F" : r?.DiemChu, x.Value.CamThi, x.Value.SoBuoiVang);
        }).ToList();
        return new ClassGradeSheetResponse(lop.MaLopHocPhan, lop.MaMonHoc, lop.TenMonHoc, lop.MaHocKy!,
            semester ?? lop.MaHocKy!, lop.HoTenGiangVien, results.Values.Any(x => x.DaCongBo),
            results.Values.Max(x => x.NhapLucUtc), rows);
    }
}
