using Microsoft.AspNetCore.Authorization;
using QuanLySinhVien.Api.Models.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuanLySinhVien.Api.Data;
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;

namespace QuanLySinhVien.Api.Controllers
{
    [Route("api/[controller]")]
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
    [ApiController]
    public class KhoaHocController : ControllerBase
    {
        private readonly AppDbContext _context;

        public KhoaHocController(AppDbContext context)
        {
            _context = context;
        }

        private async Task EnsureTableCreatedAsync()
        {
            string sqlInit = @"
                IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'KhoaHoc')
                BEGIN
                    CREATE TABLE KhoaHoc (
                        MaKhoa NVARCHAR(50) PRIMARY KEY,
                        TenKhoa NVARCHAR(100) NOT NULL,
                        MaNganh NVARCHAR(50) NOT NULL,
                        NamBatDau INT NOT NULL,
                        ThoiGianDaoTao FLOAT NOT NULL
                    );
                END";
            await _context.Database.ExecuteSqlRawAsync(sqlInit);
        }

        // 1. Lấy danh sách Khóa học (Kiểm tra an toàn bảng NganhDaoTao)
        [HttpGet]
        public async Task<IActionResult> GetAll()
        {
            try
            {
                await EnsureTableCreatedAsync();

                var list = new List<KhoaHocDto>();
                var conn = _context.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open) await conn.OpenAsync();

                using (var cmd = conn.CreateCommand())
                {
                    // Truy vấn tự động nhận biết bảng NganhDaoTao nếu chưa tồn tại
                    cmd.CommandText = @"
                        IF OBJECT_ID('dbo.NganhDaoTao', 'U') IS NOT NULL
                        BEGIN
                            SELECT k.MaKhoa, k.TenKhoa, k.MaNganh, ISNULL(n.TenNganh, k.MaNganh) AS TenNganh, k.NamBatDau, k.ThoiGianDaoTao
                            FROM KhoaHoc k
                            LEFT JOIN NganhDaoTao n ON k.MaNganh = n.MaNganh
                        END
                        ELSE
                        BEGIN
                            SELECT k.MaKhoa, k.TenKhoa, k.MaNganh, k.MaNganh AS TenNganh, k.NamBatDau, k.ThoiGianDaoTao
                            FROM KhoaHoc k
                        END";

                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            list.Add(new KhoaHocDto
                            {
                                MaKhoa = reader["MaKhoa"]?.ToString() ?? "",
                                TenKhoa = reader["TenKhoa"]?.ToString() ?? "",
                                MaNganh = reader["MaNganh"]?.ToString() ?? "",
                                TenNganh = reader["TenNganh"]?.ToString() ?? "",
                                NamBatDau = reader["NamBatDau"] != DBNull.Value ? Convert.ToInt32(reader["NamBatDau"]) : 2026,
                                ThoiGianDaoTao = reader["ThoiGianDaoTao"] != DBNull.Value ? Convert.ToDouble(reader["ThoiGianDaoTao"]) : 4.0
                            });
                        }
                    }
                }

                return Ok(list);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = $"Lỗi CSDL KhoaHoc: {ex.Message}" });
            }
        }

        // 2. Thêm mới Khóa học
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] KhoaHocInput model)
        {
            try
            {
                await EnsureTableCreatedAsync();

                if (string.IsNullOrWhiteSpace(model.MaKhoa) || string.IsNullOrWhiteSpace(model.TenKhoa) || string.IsNullOrWhiteSpace(model.MaNganh))
                    return BadRequest(new { message = "Vui lòng nhập đầy đủ Mã khóa, Tên khóa và Ngành đào tạo!" });

                var conn = _context.Database.GetDbConnection();
                if (conn.State != ConnectionState.Open) await conn.OpenAsync();

                using (var cmd = conn.CreateCommand())
                {
                    cmd.AddParameter("@ma", model.MaKhoa.Trim());
                    cmd.CommandText = "SELECT COUNT(1) FROM KhoaHoc WHERE MaKhoa = @ma";
                    var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                    if (count > 0)
                        return BadRequest(new { message = $"Mã khóa [{model.MaKhoa}] đã tồn tại!" });
                }

                string sqlInsert = @"
                    INSERT INTO KhoaHoc (MaKhoa, TenKhoa, MaNganh, NamBatDau, ThoiGianDaoTao)
                    VALUES ({0}, {1}, {2}, {3}, {4});";

                await _context.Database.ExecuteSqlRawAsync(sqlInsert, model.MaKhoa.Trim(), model.TenKhoa.Trim(), model.MaNganh.Trim(), model.NamBatDau, model.ThoiGianDaoTao);
                return Ok(new { message = "Thêm khóa học thành công!" });
            }
            catch (Exception ex)
            {
                return BadRequest(new { message = $"Lỗi tạo khóa học: {ex.Message}" });
            }
        }

        // 3. Cập nhật thông tin Khóa học
        [HttpPut("{maKhoa}")]
        public async Task<IActionResult> Update(string maKhoa, [FromBody] KhoaHocInput model)
        {
            try
            {
                await EnsureTableCreatedAsync();

                string sqlUpdate = @"
                    UPDATE KhoaHoc 
                    SET TenKhoa = {1}, MaNganh = {2}, NamBatDau = {3}, ThoiGianDaoTao = {4}
                    WHERE MaKhoa = {0};";

                await _context.Database.ExecuteSqlRawAsync(sqlUpdate, maKhoa.Trim(), model.TenKhoa.Trim(), model.MaNganh.Trim(), model.NamBatDau, model.ThoiGianDaoTao);
                return Ok(new { message = "Cập nhật khóa học thành công!" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = $"Lỗi cập nhật: {ex.Message}" });
            }
        }

        // 4. Xóa Khóa học
        [HttpDelete("{maKhoa}")]
        public async Task<IActionResult> Delete(string maKhoa)
        {
            try
            {
                await EnsureTableCreatedAsync();

                await EnsureMonHocKhoaTableAsync();
                string sqlDelete = "DELETE FROM MonHocKhoaHoc WHERE MaKhoa = {0}; DELETE FROM KhoaHoc WHERE MaKhoa = {0};";
                await _context.Database.ExecuteSqlRawAsync(sqlDelete, maKhoa.Trim());
                return Ok(new { message = "Xóa khóa học thành công!" });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = $"Lỗi khi xóa: {ex.Message}" });
            }
        }

        // 5. Ghi kế hoạch đào tạo CBQL đã chốt vào chương trình đào tạo của ngành + khóa tuyển sinh,
        // để phía đăng ký học phần của sinh viên nhận môn mới. Chỉ thêm môn còn thiếu, không xóa môn đã có.
        [HttpPost("{maKhoa}/ke-hoach-dao-tao")]
        public async Task<IActionResult> DongBoKeHoach(string maKhoa, [FromBody] List<KeHoachHocKyInput> hocKys, CancellationToken ct)
        {
            if (hocKys is null || hocKys.Count == 0) return Ok(new { themMoi = 0 });
            await EnsureTableCreatedAsync();
            var code = maKhoa.Trim();
            var maNganh = await _context.Database.SqlQuery<string>($"SELECT MaNganh AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            var namBatDau = await _context.Database.SqlQuery<int>($"SELECT NamBatDau AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            var thoiGian = await _context.Database.SqlQuery<double>($"SELECT ThoiGianDaoTao AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            if (maNganh is null) return NotFound(new { message = "Không tìm thấy khóa học." });

            // Khóa của CBQL (K2024-CNTT, năm 2024) ứng với khóa tuyển sinh cùng năm bắt đầu (K2024) mà hồ sơ sinh viên dùng.
            var intake = await _context.Database.SqlQuery<string>($"SELECT maKhoa AS Value FROM KhoaTuyenSinh WHERE namBatDau = {namBatDau}").FirstOrDefaultAsync(ct);
            if (intake is null)
            {
                intake = $"K{namBatDau}";
                var namKetThuc = namBatDau + (int)Math.Ceiling(thoiGian <= 0 ? 4 : thoiGian);
                await _context.Database.ExecuteSqlInterpolatedAsync($"IF NOT EXISTS (SELECT 1 FROM KhoaTuyenSinh WHERE maKhoa = {intake}) INSERT INTO KhoaTuyenSinh (maKhoa, namBatDau, namKetThuc) VALUES ({intake}, {namBatDau}, {namKetThuc})", ct);
            }

            var plan = await _context.KeHoachDaoTaos.Include(x => x.MonHocs).FirstOrDefaultAsync(x => x.MaNganh == maNganh && x.MaKhoa == intake, ct);
            if (plan is null)
            {
                plan = new KeHoachDaoTao { MaNganh = maNganh, MaKhoa = intake, TenKhoaDaoTao = $"Khóa {namBatDau}", TenChuongTrinh = $"Chương trình đào tạo {maNganh} - {intake}" };
                _context.KeHoachDaoTaos.Add(plan);
            }
            var courses = (await _context.MonHocs.Select(x => x.MaMonHoc).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var hk in hocKys.Where(x => x.ThuTuHocKy is >= 1 and <= 20))
                foreach (var mon in hk.MonHocs ?? [])
                {
                    if (string.IsNullOrWhiteSpace(mon.MaMonHoc) || !courses.Contains(mon.MaMonHoc)
                        || plan.MonHocs.Any(x => string.Equals(x.MaMonHoc, mon.MaMonHoc, StringComparison.OrdinalIgnoreCase))) continue;
                    plan.MonHocs.Add(new MonKeHoachDaoTao { KeHoachDaoTaoId = plan.Id, MaMonHoc = mon.MaMonHoc, ThuTuHocKy = hk.ThuTuHocKy, BatBuoc = !mon.LaMonTuChon });
                    added++;
                }
            await _context.SaveChangesAsync(ct);
            return Ok(new { themMoi = added, chuongTrinh = plan.TenChuongTrinh });
        }

        // 6. CBQL gỡ một môn khỏi học kỳ trong kế hoạch: bỏ môn đó khỏi chương trình đào tạo của khóa
        // (chỉ khi môn nằm đúng học kỳ đó). Không gỡ được khi sinh viên khóa này đang học/đăng ký môn ở học kỳ chưa kết thúc.
        [HttpDelete("{maKhoa}/ke-hoach-dao-tao/{maMonHoc}")]
        public async Task<IActionResult> GoMonKhoiKeHoach(string maKhoa, string maMonHoc, [FromQuery] int thuTuHocKy, CancellationToken ct)
        {
            await EnsureTableCreatedAsync();
            var code = maKhoa.Trim();
            var maNganh = await _context.Database.SqlQuery<string>($"SELECT MaNganh AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            if (maNganh is null) return NotFound(new { message = "Không tìm thấy khóa học." });
            var namBatDau = await _context.Database.SqlQuery<int>($"SELECT NamBatDau AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            var intake = await _context.Database.SqlQuery<string>($"SELECT maKhoa AS Value FROM KhoaTuyenSinh WHERE namBatDau = {namBatDau}").FirstOrDefaultAsync(ct);
            var plan = intake is null ? null : await _context.KeHoachDaoTaos.FirstOrDefaultAsync(x => x.MaNganh == maNganh && x.MaKhoa == intake, ct);
            var row = plan is null ? null : await _context.MonKeHoachDaoTaos
                .FirstOrDefaultAsync(x => x.KeHoachDaoTaoId == plan.Id && x.MaMonHoc == maMonHoc && x.ThuTuHocKy == thuTuHocKy, ct);
            // Môn chưa có trong chương trình (hoặc nằm ở học kỳ khác do nhà trường xếp) thì chỉ gỡ khỏi trang kế hoạch.
            if (row is null) return Ok(new { daGo = false });

            var today = DateTime.Today;
            var year = namBatDau.ToString();
            var dangHoc = await _context.DanhSachSinhVienLops.AnyAsync(x => x.LopHocPhan.MaMonHoc == maMonHoc
                && x.SinhVien.KhoaHoc != null && x.SinhVien.KhoaHoc.StartsWith(year)
                && _context.HocKys.Any(h => h.MaHocKy == x.LopHocPhan.MaHocKy && (h.NgayKetThuc == null || h.NgayKetThuc >= today)), ct);
            if (dangHoc)
                return Conflict(new { message = $"Sinh viên khóa {namBatDau} đang đăng ký môn {maMonHoc} trong học kỳ chưa kết thúc, không thể gỡ môn khỏi kế hoạch." });

            _context.MonKeHoachDaoTaos.Remove(row);
            _context.DieuKienHocPhans.RemoveRange(_context.DieuKienHocPhans.Where(x => x.KeHoachDaoTaoId == plan!.Id && (x.MaMonHoc == maMonHoc || x.MaMonDieuKien == maMonHoc)));
            await _context.SaveChangesAsync(ct);
            return Ok(new { daGo = true });
        }

        // Bảng nối khóa học ↔ môn học: những môn CBQL đã nhập (từ Excel) cho riêng một khóa, kèm học kỳ dự kiến
        // (thứ tự học kỳ trong chương trình: 1, 2, 3...). Không đặt khóa ngoại vì môn học bị xóa bằng SQL thuần;
        // khi đọc chỉ lấy môn còn tồn tại.
        private Task EnsureMonHocKhoaTableAsync() => _context.Database.ExecuteSqlRawAsync(@"
            IF OBJECT_ID('dbo.MonHocKhoaHoc', 'U') IS NULL
                CREATE TABLE MonHocKhoaHoc (
                    MaKhoa NVARCHAR(50) NOT NULL,
                    MaMonHoc NVARCHAR(30) NOT NULL,
                    ThuTuHocKy INT NULL,
                    ThoiGianNhap DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    CONSTRAINT PK_MonHocKhoaHoc PRIMARY KEY (MaKhoa, MaMonHoc)
                );
            ELSE IF COL_LENGTH('dbo.MonHocKhoaHoc', 'ThuTuHocKy') IS NULL
                ALTER TABLE MonHocKhoaHoc ADD ThuTuHocKy INT NULL;");

        /// <summary>Số học kỳ của khóa: 4 năm → 8, 3.5 năm → 7 (giống ô chọn học kỳ ở trang kế hoạch).</summary>
        public static int SoHocKy(double thoiGianDaoTao) => (int)Math.Round((thoiGianDaoTao <= 0 ? 4 : thoiGianDaoTao) * 2);

        public sealed class MonHocKhoaDong { public string MaMonHoc { get; set; } = string.Empty; public int? ThuTuHocKy { get; set; } }

        // 7. Danh sách môn của riêng một khóa, kèm học kỳ (bước lập danh sách môn học theo kế hoạch lọc theo học kỳ).
        [HttpGet("{maKhoa}/mon-hoc")]
        public async Task<IActionResult> MonHocCuaKhoa(string maKhoa, CancellationToken ct)
        {
            await EnsureTableCreatedAsync();
            await EnsureMonHocKhoaTableAsync();
            var code = maKhoa.Trim();
            var maNganh = await _context.Database.SqlQuery<string>($"SELECT MaNganh AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            if (maNganh is null) return NotFound(new { message = "Không tìm thấy khóa học." });

            // Khóa tạo trước khi có chức năng nhập Excel: các môn đã nằm trong chương trình đào tạo của khóa
            // vẫn là môn của khóa, nên tự gắn vào cùng học kỳ trong chương trình (gắn rồi thì bỏ qua).
            var namBatDau = await _context.Database.SqlQuery<int>($"SELECT NamBatDau AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            var intake = await _context.Database.SqlQuery<string>($"SELECT maKhoa AS Value FROM KhoaTuyenSinh WHERE namBatDau = {namBatDau}").FirstOrDefaultAsync(ct);
            if (intake is not null)
            {
                var inPlan = await _context.MonKeHoachDaoTaos.AsNoTracking()
                    .Where(x => x.KeHoach.MaNganh == maNganh && x.KeHoach.MaKhoa == intake)
                    .GroupBy(x => x.MaMonHoc).Select(g => new { MaMonHoc = g.Key, HocKy = g.Min(x => x.ThuTuHocKy) }).ToListAsync(ct);
                foreach (var mon in inPlan)
                    await _context.Database.ExecuteSqlInterpolatedAsync(
                        $"IF NOT EXISTS (SELECT 1 FROM MonHocKhoaHoc WHERE MaKhoa = {code} AND MaMonHoc = {mon.MaMonHoc}) INSERT INTO MonHocKhoaHoc (MaKhoa, MaMonHoc, ThuTuHocKy) VALUES ({code}, {mon.MaMonHoc}, {mon.HocKy})", ct);
            }

            var links = await _context.Database.SqlQuery<MonHocKhoaDong>($"SELECT MaMonHoc, ThuTuHocKy FROM MonHocKhoaHoc WHERE MaKhoa = {code}").ToListAsync(ct);
            var hocKyTheoMon = links.ToDictionary(x => x.MaMonHoc, x => x.ThuTuHocKy, StringComparer.OrdinalIgnoreCase);
            var maMons = links.Select(x => x.MaMonHoc).ToList();
            var monHocs = await _context.MonHocs.AsNoTracking().Where(x => maMons.Contains(x.MaMonHoc)).OrderBy(x => x.MaMonHoc).ToListAsync(ct);
            return Ok(monHocs.Select(x => new
            {
                x.MaMonHoc, x.TenMonHoc, x.MaNganh, x.SoTinChi, x.SoTietLyThuyet, x.SoTietThucHanh, x.LaMonTuChon,
                ThuTuHocKy = hocKyTheoMon.GetValueOrDefault(x.MaMonHoc)
            }));
        }

        public const int MaxExcelRows = 1000;

        // 8. Nhập danh sách môn học của một khóa từ Excel (trình duyệt đọc file, gửi các dòng lên đây).
        // Thiếu hoặc sai thông tin ở bất kỳ dòng nào thì không lưu gì cả. Môn đã có (trùng mã hoặc tên)
        // thì không thêm lại vào danh sách môn học, nhưng vẫn được gắn vào khóa.
        // Mỗi lần nhập THAY toàn bộ danh sách môn của khóa (để sửa file sai rồi nhập lại).
        [HttpPost("{maKhoa}/mon-hoc/nhap-excel")]
        public async Task<IActionResult> NhapMonHocExcel(string maKhoa, [FromBody] List<MonHocExcelRow>? rows, CancellationToken ct)
        {
            await EnsureTableCreatedAsync();
            await EnsureMonHocKhoaTableAsync();
            var code = maKhoa.Trim();
            var thoiGian = await _context.Database.SqlQuery<double?>($"SELECT ThoiGianDaoTao AS Value FROM KhoaHoc WHERE MaKhoa = {code}").FirstOrDefaultAsync(ct);
            if (thoiGian is null) return NotFound(new { message = "Không tìm thấy khóa học." });
            if (rows is null || rows.Count == 0)
                return BadRequest(new { message = "File Excel không có dòng môn học nào." });
            if (rows.Count > MaxExcelRows)
                return BadRequest(new { message = $"Mỗi lần nhập tối đa {MaxExcelRows} môn học." });

            // Ngành hợp lệ: ngành của chương trình đào tạo (NganhHoc) hoặc ngành ở trang quản lý môn học (NganhDaoTao, nếu có).
            var majors = await _context.Database.SqlQuery<string>($"SELECT CAST(maNganh AS nvarchar(50)) AS Value FROM NganhHoc").ToListAsync(ct);
            if (await _context.Database.SqlQuery<int>($"SELECT CASE WHEN OBJECT_ID('dbo.NganhDaoTao', 'U') IS NULL THEN 0 ELSE 1 END AS Value").SingleAsync(ct) == 1)
                majors.AddRange(await _context.Database.SqlQuery<string>($"SELECT CAST(MaNganh AS nvarchar(50)) AS Value FROM NganhDaoTao").ToListAsync(ct));
            var parsed = MonHocExcelRow.Validate(rows, majors.ToHashSet(StringComparer.OrdinalIgnoreCase), SoHocKy(thoiGian.Value), out var errors);
            if (errors.Count > 0)
                return BadRequest(new { message = "File Excel thiếu hoặc sai thông tin, chưa tải lên môn học nào.", loi = errors });

            var strategy = _context.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                _context.ChangeTracker.Clear();
                await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var existing = await _context.MonHocs.AsNoTracking().Select(x => new { x.MaMonHoc, x.TenMonHoc }).ToListAsync(ct);
                var byCode = existing.ToDictionary(x => x.MaMonHoc.Trim(), x => (Ma: x.MaMonHoc, Ten: x.TenMonHoc.Trim()), StringComparer.OrdinalIgnoreCase);
                var byName = existing.GroupBy(x => x.TenMonHoc.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().MaMonHoc, StringComparer.OrdinalIgnoreCase);
                var added = new List<string>(); var duplicates = new List<string>(); var conflicts = new List<string>();
                // Môn được gắn vào khóa → (học kỳ, dòng Excel).
                var linked = new Dictionary<string, (int HocKy, int Dong)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (dong, mon, hocKy) in parsed)
                {
                    string target;
                    if (byCode.TryGetValue(mon.MaMonHoc, out var sameCode))
                    {
                        // Trùng mã mà khác tên thường là gõ nhầm: từ chối cả file để không gắn nhầm môn.
                        if (!string.Equals(sameCode.Ten, mon.TenMonHoc, StringComparison.OrdinalIgnoreCase))
                        {
                            conflicts.Add($"Dòng {dong}: mã {mon.MaMonHoc} đã có trong danh sách môn học với tên \"{sameCode.Ten}\", khác tên \"{mon.TenMonHoc}\".");
                            continue;
                        }
                        duplicates.Add($"{mon.MaMonHoc} - {mon.TenMonHoc}");
                        target = sameCode.Ma;
                    }
                    else if (byName.TryGetValue(mon.TenMonHoc, out var sameName))
                    {
                        // Mã mới nhưng tên đã có: là cùng một môn, dùng lại môn sẵn có thay vì thêm bản sao.
                        duplicates.Add($"{mon.MaMonHoc} - {mon.TenMonHoc} (trùng tên với môn {sameName})");
                        target = sameName;
                    }
                    else
                    {
                        _context.MonHocs.Add(mon);
                        added.Add(mon.MaMonHoc);
                        target = mon.MaMonHoc;
                    }
                    if (linked.TryGetValue(target, out var before))
                    {
                        conflicts.Add($"Dòng {dong}: môn {target} đã có ở dòng {before.Dong} của file, mỗi môn chỉ xếp vào một học kỳ.");
                        continue;
                    }
                    linked[target] = (hocKy, dong);
                }
                if (conflicts.Count > 0)
                    return (IActionResult)BadRequest(new { message = "File Excel có môn bị trùng, chưa tải lên môn học nào.", loi = conflicts });
                await _context.SaveChangesAsync(ct);
                await _context.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM MonHocKhoaHoc WHERE MaKhoa = {code}", ct);
                foreach (var (maMon, link) in linked)
                    await _context.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO MonHocKhoaHoc (MaKhoa, MaMonHoc, ThuTuHocKy) VALUES ({code}, {maMon}, {link.HocKy})", ct);
                await transaction.CommitAsync(ct);
                return (IActionResult)Ok(new
                {
                    themMoi = added.Count, trung = duplicates, soMonCuaKhoa = linked.Count,
                    theoHocKy = linked.GroupBy(x => x.Value.HocKy).OrderBy(g => g.Key).Select(g => new { hocKy = g.Key, soMon = g.Count() })
                });
            });
        }
    }

    /// <summary>Một dòng Excel môn học; mọi ô gửi dạng chuỗi để kiểm tra được ô bị bỏ trống.</summary>
    public class MonHocExcelRow
    {
        public int Dong { get; set; }
        public string? MaMonHoc { get; set; }
        public string? TenMonHoc { get; set; }
        public string? MaNganh { get; set; }
        public string? SoTinChi { get; set; }
        public string? SoTietLyThuyet { get; set; }
        public string? SoTietThucHanh { get; set; }
        public string? PhanLoai { get; set; }
        public string? HocKy { get; set; }

        public static List<(int Dong, MonHoc Mon, int HocKy)> Validate(IReadOnlyList<MonHocExcelRow> rows, ISet<string> majors, int soHocKy, out List<string> errors)
        {
            errors = [];
            var result = new List<(int Dong, MonHoc Mon, int HocKy)>();
            var codeLines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var nameLines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rows.Count; i++)
            {
                var r = rows[i] ?? new MonHocExcelRow();
                var line = r.Dong > 0 ? r.Dong : i + 2;
                var fields = new (string Name, string? Value)[]
                {
                    ("Mã môn học", r.MaMonHoc), ("Tên môn học", r.TenMonHoc), ("Mã ngành", r.MaNganh), ("Số tín chỉ", r.SoTinChi),
                    ("Số tiết lý thuyết", r.SoTietLyThuyet), ("Số tiết thực hành", r.SoTietThucHanh), ("Phân loại", r.PhanLoai), ("Học kỳ", r.HocKy)
                };
                var missing = fields.Where(f => string.IsNullOrWhiteSpace(f.Value)).Select(f => f.Name).ToList();
                if (missing.Count > 0) { errors.Add($"Dòng {line}: thiếu {string.Join(", ", missing)}."); continue; }

                var problems = new List<string>();
                var ma = r.MaMonHoc!.Trim(); var ten = r.TenMonHoc!.Trim(); var nganh = r.MaNganh!.Trim();
                if (ma.Length > 30) problems.Add("mã môn học dài quá 30 ký tự");
                if (ten.Length > 200) problems.Add("tên môn học dài quá 200 ký tự");
                if (!majors.Contains(nganh)) problems.Add($"mã ngành '{nganh}' không có trong hệ thống");
                var tc = ParseCount(r.SoTinChi); var lt = ParseCount(r.SoTietLyThuyet); var th = ParseCount(r.SoTietThucHanh);
                if (tc is null or 0) problems.Add("số tín chỉ phải là số nguyên lớn hơn 0");
                if (lt is null) problems.Add("số tiết lý thuyết phải là số nguyên không âm");
                if (th is null) problems.Add("số tiết thực hành phải là số nguyên không âm");
                if (lt == 0 && th == 0) problems.Add("môn phải có tiết lý thuyết hoặc thực hành");
                var loai = Plain(r.PhanLoai!);
                bool? tuChon = loai is "bat buoc" ? false : loai is "tu chon" ? true : null;
                if (tuChon is null) problems.Add("phân loại chỉ nhận 'Bắt buộc' hoặc 'Tự chọn'");
                var hocKy = ParseHocKy(r.HocKy!);
                if (hocKy is null || hocKy < 1 || hocKy > soHocKy) problems.Add($"học kỳ phải là số từ 1 đến {soHocKy} (khóa có {soHocKy} học kỳ)");
                if (codeLines.TryGetValue(ma, out var sameCodeLine)) problems.Add($"mã môn {ma} trùng với dòng {sameCodeLine} trong file");
                else if (nameLines.TryGetValue(ten, out var sameNameLine)) problems.Add($"tên môn \"{ten}\" trùng với dòng {sameNameLine} trong file");
                codeLines.TryAdd(ma, line); nameLines.TryAdd(ten, line);
                if (problems.Count > 0) { errors.Add($"Dòng {line}: {string.Join("; ", problems)}."); continue; }

                result.Add((line, new MonHoc
                {
                    MaMonHoc = ma, TenMonHoc = ten, MaNganh = nganh, SoTinChi = tc!.Value,
                    SoTietLyThuyet = lt!.Value, SoTietThucHanh = th!.Value,
                    // Cùng cách tính tín chỉ LT/TH với form thêm môn ở trang Quản lý môn học.
                    SoTinChiLyThuyet = lt > 0 ? lt.Value / 15 : tc.Value, SoTinChiThucHanh = th > 0 ? th.Value / 30 : 0,
                    LaMonTuChon = tuChon!.Value
                }, hocKy!.Value));
            }
            return result;
        }

        // Học kỳ ghi số thứ tự trong chương trình: "3", "HK3", "Học kỳ 3" đều là học kỳ 3.
        private static int? ParseHocKy(string value)
        {
            var text = Plain(value).Replace("hoc ky", "").Replace("hk", "").Trim();
            return ParseCount(text);
        }

        private static int? ParseCount(string? value) =>
            decimal.TryParse(value?.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && number >= 0 && number == decimal.Truncate(number) && number <= 1000 ? (int)number : null;

        private static string Plain(string value)
        {
            var normalized = value.Trim().ToLowerInvariant().Replace('đ', 'd').Normalize(System.Text.NormalizationForm.FormD);
            var chars = normalized.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark);
            return string.Join(' ', new string(chars.ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    public class KeHoachHocKyInput
    {
        public int ThuTuHocKy { get; set; }
        public List<KeHoachMonInput>? MonHocs { get; set; }
    }

    public class KeHoachMonInput
    {
        public string MaMonHoc { get; set; } = string.Empty;
        public bool LaMonTuChon { get; set; }
    }

    public class KhoaHocDto
    {
        public string MaKhoa { get; set; } = string.Empty;
        public string TenKhoa { get; set; } = string.Empty;
        public string MaNganh { get; set; } = string.Empty;
        public string TenNganh { get; set; } = string.Empty;
        public int NamBatDau { get; set; }
        public double ThoiGianDaoTao { get; set; }
    }

    public class KhoaHocInput
    {
        public string MaKhoa { get; set; } = string.Empty;
        public string TenKhoa { get; set; } = string.Empty;
        public string MaNganh { get; set; } = string.Empty;
        public int NamBatDau { get; set; }
        public double ThoiGianDaoTao { get; set; }
    }
}