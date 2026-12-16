using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using QuanLySinhVien.Api.Contracts.Faces;
using QuanLySinhVien.Api.Controllers;
using QuanLySinhVien.Api.Data;
using QuanLySinhVien.Api.Models.Entities;
using QuanLySinhVien.Api.Services;
using SkiaSharp;

internal static class AttendanceChecks
{
    private static string Jpeg(byte shade) { using var bitmap = new SKBitmap(400, 400); bitmap.Erase(new SKColor(shade, shade, shade)); using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85); return Convert.ToBase64String(data.ToArray()); }
    private static string[] RegistrationFrames() => [Jpeg(40), Jpeg(80), Jpeg(120)];
    private static string[] FreshFrames() => Enumerable.Range(0, 3).Select(_ => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()))).ToArray();
    private static int _count;
    private static void Check(bool success, string label)
    { if (!success) throw new Exception(label); _count++; Console.WriteLine("PASS: " + label); }
    private static string? Code(IActionResult result) => (result as ObjectResult)?.Value?.GetType().GetProperty("code")?.GetValue((result as ObjectResult)?.Value)?.ToString();
    private static T Value<T>(IActionResult result) => (T)((OkObjectResult)result).Value!;
    public static async Task Run()
    {
        var provider = new EphemeralDataProtectionProvider(); var tokens = new AttendanceQrTokens(provider);
        var now = DateTime.UtcNow; var id = Guid.NewGuid(); var token = tokens.Issue(id, "stamp", now.AddSeconds(AttendanceQrTokens.LifetimeSeconds));
        Check(tokens.Read(token, now)?.SessionId == id, "protected QR round-trip");
        Check(tokens.Read(token, now.AddSeconds(14.9))?.SessionId == id, "QR still valid just before 15 seconds");
        Check(tokens.Read(token, now.AddSeconds(15)) == null, "QR expires exactly 15 seconds after issue");
        Check(tokens.Read(tokens.Issue(id, "stamp", now.AddSeconds(30)), now) == null, "QR claiming more than 15 seconds of life is rejected");
        Check(tokens.Read(token[..^4] + "xxxx", now) == null && tokens.Read("bad", now) == null, "tampered and foreign QR rejected");
        FaceEvidenceService.ValidateMotion([0.01, 0.20, 0.02], "left");
        FaceEvidenceService.ValidateMotion([0.01, -0.20, 0.02], "right");
        Check(true, "both motion directions supported");
        foreach (var poses in new double[][] { [0, 0, 0], [0, -0.20, 0], [0, 0.20, 0.5], [double.NaN, 0.2, 0] })
        {
            try { FaceEvidenceService.ValidateMotion(poses, "left"); throw new Exception("Invalid motion accepted"); }
            catch (FaceEvidenceException e) { Check(e.Code == "LivenessFailed", "stationary/wrong/incomplete/nonfinite motion rejected"); }
        }
        await using var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options); await db.Database.EnsureCreatedAsync();
        var recognition = new FaceRecognitionService(db, provider, Options.Create(new FaceRecognitionOptions()));
        var photos = new FaceReviewPhotos(provider);
        var vector = new double[512]; vector[0] = 1;
        var lesson = new BuoiHoc { MaBuoiHoc = "BH", NgayHocCuThe = now.Date, TrangThaiBuoiHoc = "DangDienRa",
            LichHoc = new LichHoc { MaLichHoc = "LH", MaPhong = "P", PhongHoc = new() { MaPhong = "P", TenPhong = "P" },
                LopHocPhan = new() { MaLopHocPhan = "LOP", MaHocKy = "HK", MonHoc = new() { MaMonHoc = "MH", TenMonHoc = "Test" },
                    GiangVien = new() { MaGiangVien = "GV", HoTen = "Lecturer" } } } };
        db.BuoiHocs.Add(lesson);
        db.SinhViens.AddRange(new SinhVien { MaSinhVien = "SV1", HoTen = "Student 1", Email = "s1@example.invalid", AnhDaiDien = "https://avatar.example.invalid/student.jpg" },
            new SinhVien { MaSinhVien = "SV2", HoTen = "Student 2", Email = "s2@example.invalid" });
        db.DanhSachSinhVienLops.Add(new() { MaSinhVien = "SV1", MaLopHocPhan = "LOP" });
        db.HoSoKhuonMats.Add(new() { MaHoSo = "FACE", MaSinhVien = "SV1", VectorJson = recognition.ProtectDescriptor(vector), ThoiGianCapNhat = now, ApprovedAtUtc = now,
            RegistrationPhotosProtected = photos.ProtectRegistration(RegistrationFrames()), ReviewVersion = Guid.NewGuid() });
        await db.SaveChangesAsync();
        var fake = new Evidence(vector);
        QrAttendanceController Controller(string name, string role, CampusLocationSettings? campus = null, bool boQuaKhungGio = true)
        {
            // Kiểm tra này chạy ngoại tuyến nên ảnh vẫn lưu trong cơ sở dữ liệu, không gọi Cloudinary.
            // Mặc định chưa cấu hình tọa độ cơ sở, nên phần lớn kiểm tra không xét vị trí.
            // Mặc định bỏ khóa giờ để kết quả không phụ thuộc giờ chạy; khóa giờ được kiểm tra riêng.
            var c = new QrAttendanceController(db, tokens, fake, recognition, photos,
                new DatabaseFacePhotoStorage(photos), campus ?? new CampusLocationSettings(),
                new AttendanceDemoSettings { BoQuaKhungGio = boQuaKhungGio },
                NullLogger<QrAttendanceController>.Instance);
            var services = new ServiceCollection().AddSingleton(Options.Create(new FaceRecognitionOptions())).BuildServiceProvider();
            c.ControllerContext = new() { HttpContext = new DefaultHttpContext { RequestServices = services,
                User = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, name), new(ClaimTypes.Role, role)], "test")) } };
            return c;
        }
        var lecturer = Controller("GV", RoleNames.GiangVien); var student = Controller("SV1", RoleNames.SinhVien);
        var officer = Controller("CBQL", RoleNames.CanBoQuanLy);
        var admin = Controller("ADMIN", RoleNames.Admin);
        Check(await lecturer.Pending(default) is ForbidResult && await lecturer.ApprovalChallenge("SV1", default) is ForbidResult
            && await lecturer.Approve("SV1", new(), default) is ForbidResult && await lecturer.Revoke("SV1", default) is ForbidResult,
            "lecturer cannot list, issue approval challenge, approve or revoke face profiles");
        Check(await officer.Pending(default) is OkObjectResult && await admin.Pending(default) is OkObjectResult, "CBQL and Admin may manage global profiles without teaching the student");
        Check((await Controller("OTHER", RoleNames.GiangVien).Open("BH", new(10), default) as ObjectResult)?.StatusCode == 404, "another lecturer cannot open this lesson");

        // Khóa mở phiên QR: chỉ buổi hôm nay; giảng viên phải trong giờ lên lớp, học vụ được mở cả ngày.
        var homNayVn = ClassPeriods.BayGioVietNam().Date;
        db.BuoiHocs.AddRange(
            new BuoiHoc { MaBuoiHoc = "BH-HOMQUA", MaLichHoc = "LH", NgayHocCuThe = homNayVn.AddDays(-1), TrangThaiBuoiHoc = "ChuaDienRa" },
            new BuoiHoc { MaBuoiHoc = "BH-HOMNAY", MaLichHoc = "LH", NgayHocCuThe = homNayVn, TrangThaiBuoiHoc = "ChuaDienRa" });
        await db.SaveChangesAsync();
        // Hủy đăng ký: lớp đã có buổi học diễn ra (hôm qua) hoặc học kỳ đã khai giảng thì coi là đang học.
        Check(await TrainingEnrollmentService.StartedClassCodes(db, homNayVn).ContainsAsync("LOP"),
            "class with a past lesson counts as started and cannot be cancelled");
        Check(!await TrainingEnrollmentService.StartedClassCodes(db, homNayVn.AddDays(-3)).ContainsAsync("LOP"),
            "class whose lessons are all in the future is not started");
        db.HocKys.Add(new HocKyThucTe { MaHocKy = "HK-SAU", TenHocKy = "Sau", NgayBatDau = homNayVn.AddDays(30), NgayKetThuc = homNayVn.AddDays(150) });
        db.HocKys.Add(new HocKyThucTe { MaHocKy = "HK-NAY", TenHocKy = "Nay", NgayBatDau = homNayVn.AddDays(-10), NgayKetThuc = homNayVn.AddDays(100) });
        await db.SaveChangesAsync();
        var lop = await db.LopHocPhans.SingleAsync(x => x.MaLopHocPhan == "LOP");
        var hocKyGoc = lop.MaHocKy;
        lop.MaHocKy = "HK-NAY"; await db.SaveChangesAsync();
        Check(await TrainingEnrollmentService.StartedClassCodes(db, homNayVn.AddDays(-5)).ContainsAsync("LOP"),
            "class in a semester that has begun counts as started");
        lop.MaHocKy = hocKyGoc; await db.SaveChangesAsync();
        var lecturerLocked = Controller("GV", RoleNames.GiangVien, boQuaKhungGio: false);
        var officerLocked = Controller("CBQL", RoleNames.CanBoQuanLy, boQuaKhungGio: false);
        Check(Code(await lecturerLocked.Open("BH-HOMQUA", new(10), default)) == "OutsideAttendanceDay",
            "nobody opens QR attendance for a past lesson");
        // Lịch học mẫu không khai báo tiết nên giảng viên luôn ngoài khung giờ.
        Check(Code(await lecturerLocked.Open("BH-HOMNAY", new(10), default)) == "OutsideAttendanceWindow",
            "lecturer cannot open QR attendance outside class hours");
        // Admin/CBQL không tạo phiên QR: bị chặn ở attribute và không thấy buổi học nào để mở.
        Check(Code(await officerLocked.Open("BH-HOMNAY", new(10), default)) == "LessonNotFound",
            "academic staff cannot open QR attendance");
        Check(new[] { nameof(QrAttendanceController.Lessons), nameof(QrAttendanceController.Open), nameof(QrAttendanceController.GetQr),
                nameof(QrAttendanceController.Close), nameof(QrAttendanceController.Results) }
            .All(name => typeof(QrAttendanceController).GetMethod(name)!
                .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
                .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Roles == RoleNames.GiangVien),
            "only lecturers may list, open, project, close and read QR sessions");
        Check(Value<IEnumerable<AttendanceSessionSummary>>(await lecturerLocked.Lessons(default)).All(x => x.NgayHoc.Date == homNayVn),
            "lesson list only offers today's lessons");
        db.PhienDiemDanhs.RemoveRange(db.PhienDiemDanhs.Where(x => x.MaBuoiHoc == "BH-HOMNAY"));
        db.BuoiHocs.RemoveRange(db.BuoiHocs.Where(x => x.MaBuoiHoc == "BH-HOMQUA" || x.MaBuoiHoc == "BH-HOMNAY"));
        await db.SaveChangesAsync();
        await lecturer.Open("BH", new(10), default);
        var session = await db.PhienDiemDanhs.AsNoTracking().SingleAsync(x => x.DongLucUtc == null);
        var qr = Value<AttendanceQrResponse>(await lecturer.GetQr(session.Id, default));
        Check(qr.SessionExpiresAtUtc.Kind == DateTimeKind.Utc && qr.QrExpiresAtUtc.Kind == DateTimeKind.Utc,
            "QR response preserves UTC timezone after database read for browser countdown");
        Check(Math.Abs((qr.QrExpiresAtUtc - qr.ServerNowUtc).TotalSeconds - AttendanceQrTokens.LifetimeSeconds) < 0.001
                && qr.ServerNowUtc.Kind == DateTimeKind.Utc,
            "each QR is issued for exactly 15 seconds and carries server time for the countdown");
        Check(Code(await Controller("SV2", RoleNames.SinhVien).Scan(new(qr.QrToken), default)) == "NotEnrolled", "student outside class rejected before capture");
        var profile = await db.HoSoKhuonMats.SingleAsync(); profile.ApprovedAtUtc = null; await db.SaveChangesAsync();
        Check(Code(await student.Scan(new(qr.QrToken), default)) == "FaceProfileNotApproved", "unapproved enrollment rejected");
        var savedVector = profile.VectorJson;
        Check(Code(await student.EnrollmentChallenge(default)) == "ProfilePendingApproval", "pending global profile cannot start another enrollment");
        Check(Code(await student.Enroll(new() { ChallengeId = Guid.NewGuid(), Consent = true, StoreReviewPhotosConsent = true, Frames = FreshFrames() }, default)) == "ProfilePendingApproval"
            && fake.Calls == 0 && await db.HoSoKhuonMats.CountAsync(x => x.MaSinhVien == "SV1" && x.VectorJson == savedVector) == 1,
            "duplicate enrollment cannot overwrite pending profile or invoke AI");
        profile.ApprovedAtUtc = now; await db.SaveChangesAsync();
        var challenge = Value<FaceChallengeResponse>(await student.Scan(new(qr.QrToken), default));
        var guidance = new FaceGuidanceRequest { ChallengeId = challenge.ChallengeId, Frame = "fixture" };
        Check(Value<FacePoseObservation>(await student.Guidance(guidance, default)).Usable
            && !await db.ChiTietDiemDanhs.AnyAsync()
            && await db.AttendanceChallenges.AnyAsync(x => x.Id == challenge.ChallengeId && x.UsedAtUtc == null),
            "live guidance returns pose without consuming nonce or creating attendance");
        Check(Code(await Controller("SV2", RoleNames.SinhVien).Guidance(guidance, default)) == "ChallengeExpired", "live guidance cannot inspect another user's challenge");
        var request = new FaceEvidenceRequest { ChallengeId = challenge.ChallengeId, Frames = FreshFrames() };
        Check(Code(await Controller("SV2", RoleNames.SinhVien).Confirm(request, default)) == "ChallengeExpired", "challenge bound to authenticated student");
        var success = await student.Confirm(request, default);
        Check(success is OkObjectResult && await db.ChiTietDiemDanhs.CountAsync() == 1 && fake.Calls == 1, "valid account and live evidence produce one attendance row");
        Check(Code(await student.Guidance(guidance, default)) == "ChallengeExpired", "consumed nonce cannot request more live guidance");
        Check(Code(await student.Confirm(request, default)) == "ChallengeExpired" && fake.Calls == 1, "replay rejected before AI runs");
        Check(Code(await student.Scan(new(qr.QrToken), default)) == "AlreadyCheckedIn", "duplicate attendance rejected");
        Check(await db.ChiTietDiemDanhs.AnyAsync(x => x.KetQuaViTri == null && x.ViDo == null),
            "chưa cấu hình cơ sở thì bản ghi không mang kết luận vị trí");
        await db.ChiTietDiemDanhs.ExecuteDeleteAsync();

        // Vị trí đi hết đường từ request tới bản ghi, và không chặn điểm danh.
        var campus = new CampusLocationSettings { ViDo = 10.785, KinhDo = 106.624, BanKinhMet = 250 };
        var sinhVienCoViTri = Controller("SV1", RoleNames.SinhVien, campus);
        challenge = Value<FaceChallengeResponse>(await sinhVienCoViTri.Scan(new(qr.QrToken), default));
        Check(await sinhVienCoViTri.Confirm(new() { ChallengeId = challenge.ChallengeId, Frames = FreshFrames() }, default)
            is ObjectResult { StatusCode: 422 } thieuViTri && JsonSerializer.Serialize(thieuViTri.Value).Contains("LocationRequired"),
            "đã cấu hình cơ sở thì thiếu vị trí bị từ chối");
        Check(await sinhVienCoViTri.Confirm(new()
        {
            ChallengeId = challenge.ChallengeId, Frames = FreshFrames(),
            ViTri = new() { ViDo = 10.7855, KinhDo = 106.624, DoChinhXacMet = 500 }
        }, default) is ObjectResult { StatusCode: 422 }, "sai số định vị quá lớn bị từ chối");
        Check(!await db.ChiTietDiemDanhs.AnyAsync(), "bị từ chối vì vị trí thì chưa ghi điểm danh");
        Check(await sinhVienCoViTri.Confirm(new()
        {
            ChallengeId = challenge.ChallengeId,
            Frames = FreshFrames(),
            ViTri = new() { ViDo = 10.803, KinhDo = 106.624, DoChinhXacMet = 8 }
        }, default) is OkObjectResult, "điểm danh ngoài khuôn viên vẫn được ghi nhận");
        var banGhiXa = await db.ChiTietDiemDanhs.SingleAsync();
        Check(banGhiXa.TrangThai == "CoMat", "ngoài khuôn viên không đổi trạng thái điểm danh");
        Check(banGhiXa.KetQuaViTri == "NgoaiKhuonVien", "bản ghi mang cảnh báo ngoài khuôn viên");
        Check(banGhiXa.KhoangCachMet is > 1_800 and < 2_200, "khoảng cách lưu lại xấp xỉ 2 km");
        Check(banGhiXa.ViDo == 10.803 && banGhiXa.DoChinhXacMet == 8, "tọa độ và sai số được lưu nguyên");
        await db.ChiTietDiemDanhs.ExecuteDeleteAsync();

        challenge = Value<FaceChallengeResponse>(await sinhVienCoViTri.Scan(new(qr.QrToken), default));
        Check(await sinhVienCoViTri.Confirm(new()
        {
            ChallengeId = challenge.ChallengeId,
            Frames = FreshFrames(),
            ViTri = new() { ViDo = 10.7855, KinhDo = 106.624, DoChinhXacMet = 8 }
        }, default) is OkObjectResult, "điểm danh trong khuôn viên được ghi nhận");
        Check((await db.ChiTietDiemDanhs.SingleAsync()).KetQuaViTri == "TrongKhuonVien",
            "bản ghi mang kết luận trong khuôn viên");
        await db.ChiTietDiemDanhs.ExecuteDeleteAsync();
        challenge = Value<FaceChallengeResponse>(await student.Scan(new(qr.QrToken), default));
        var previousCalls = fake.Calls;
        Check(Code(await student.Confirm(new() { ChallengeId = challenge.ChallengeId, Frames = request.Frames }, default)) == "EvidenceReplayed"
            && fake.Calls == previousCalls, "old photos with a fresh challenge are rejected before AI");
        challenge = Value<FaceChallengeResponse>(await student.Scan(new(qr.QrToken), default));
        request = new() { ChallengeId = challenge.ChallengeId, Frames = FreshFrames() };
        fake.BeforeReturn = async () => { await db.PhienDiemDanhs.Where(x => x.Id == session.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DongLucUtc, DateTime.UtcNow)); };
        Check(Code(await student.Confirm(request, default)) == "SessionClosed" && !await db.ChiTietDiemDanhs.AnyAsync(), "closing session during inference prevents attendance");
        fake.BeforeReturn = null;
        await lecturer.Open("BH", new(10), default);
        session = await db.PhienDiemDanhs.AsNoTracking().SingleAsync(x => x.DongLucUtc == null);
        qr = Value<AttendanceQrResponse>(await lecturer.GetQr(session.Id, default));
        challenge = Value<FaceChallengeResponse>(await student.Scan(new(qr.QrToken), default));
        request = new() { ChallengeId = challenge.ChallengeId, Frames = FreshFrames() };
        fake.FailCode = "SpoofDetected";
        Check(Code(await student.Confirm(request, default)) == "SpoofDetected" && !await db.ChiTietDiemDanhs.AnyAsync(), "spoof evidence never creates attendance");
        fake.FailCode = null; fake.Vector = new double[512]; fake.Vector[1] = 1;
        challenge = Value<FaceChallengeResponse>(await student.Scan(new(qr.QrToken), default));
        Check(Code(await student.Confirm(new() { ChallengeId = challenge.ChallengeId, Frames = FreshFrames() }, default)) == "FaceNotMatched", "another face on valid account rejected");
        Check(Code(await student.EnrollmentChallenge(default)) == "ProfileLocked", "approved face cannot be replaced by student");
        // Đăng nhập bằng khuôn mặt dùng cùng thử thách một lần và pipeline ảnh ở backend như điểm danh.
        Check(Code(await Controller("SV2", RoleNames.SinhVien).LoginChallenge(default)) == "FaceProfileMissing",
            "face login needs an existing face profile");
        var loginChallenge = Value<FaceChallengeResponse>(await student.LoginChallenge(default));
        Check(await db.AttendanceChallenges.AnyAsync(x => x.Id == loginChallenge.ChallengeId && x.Purpose == "Login" && x.UsedAtUtc == null),
            "face login issues a single-use Login challenge");
        var loginCalls = fake.Calls;
        Check(Code(await student.Confirm(new() { ChallengeId = loginChallenge.ChallengeId, Frames = FreshFrames() }, default)) == "ChallengeExpired"
                && fake.Calls == loginCalls,
            "login challenge cannot be spent on attendance");
        var loginFirst = await student.LoginVerify(new() { ChallengeId = loginChallenge.ChallengeId, Frames = FreshFrames() }, default);
        Check(fake.Calls == loginCalls + 1 && (loginFirst is NoContentResult || Code(loginFirst) == "FaceNotMatched"),
            "face login runs server-side live evidence analysis on camera frames");
        Check(Code(await student.LoginVerify(new() { ChallengeId = loginChallenge.ChallengeId, Frames = FreshFrames() }, default)) == "ChallengeExpired"
                && fake.Calls == loginCalls + 1,
            "face login challenge cannot be replayed");
        Check(new AuthController(null!).VerifyFace() is ObjectResult { StatusCode: 410 },
            "legacy browser-vector face login is retired");
        Check(Code(await officer.ApprovalChallenge("SV1", default)) == "PhotoReviewRequired", "approval no longer starts a second camera challenge");
        profile = await db.HoSoKhuonMats.SingleAsync(x => x.MaSinhVien == "SV1");
        profile.ApprovedAtUtc = null; await db.SaveChangesAsync();
        Check(await lecturer.ReviewDetail("SV1", default) is ForbidResult
            && await student.SetIdentityPhoto("SV1", new() { Frame = Jpeg(60) }, default) is ForbidResult,
            "lecturers cannot view comparison photos and students cannot supply official reference photos");
        var version = profile.ReviewVersion;
        Check(Code(await officer.Approve("SV1", new() { ProfileVersion = version }, default)) == "ComparisonRequired", "approval requires explicit staff photo-comparison confirmation");
        Check(Code(await officer.Approve("SV1", new() { ProfileVersion = version, ConfirmCompared = true }, default)) == "ReviewEvidenceMissing", "missing official portrait blocks approval rather than using the avatar");
        Check(Code(await officer.SetIdentityPhoto("SV1", new() { Frame = "bad" }, default)) == "InvalidIdentityPhoto", "invalid reference image rejected");
        Check(await officer.SetIdentityPhoto("SV1", new() { Frame = Jpeg(60) }, default) is OkObjectResult, "CBQL uploads a private official portrait from the student record");
        var reference = await db.StudentIdentityPhotos.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV1");
        Check(reference.ImageProtected != Jpeg(60) && reference.UpdatedBy == "CBQL" && photos.ReadIdentity(reference.ImageProtected) is not null, "official photo encrypted with staff provenance");
        var detail = await officer.ReviewDetail("SV1", default);
        Check(detail is OkObjectResult && !System.Text.Json.JsonSerializer.Serialize(((OkObjectResult)detail).Value).Contains("VectorJson"), "staff comparison detail excludes recognition embedding");
        var decision = new FacePhotoReviewRequest { ProfileVersion = version, IdentityPhotoVersion = reference.Version, ConfirmCompared = true };
        Check(Code(await officer.Approve("SV1", new() { ProfileVersion = Guid.NewGuid(), IdentityPhotoVersion = reference.Version, ConfirmCompared = true }, default)) == "ReviewChanged", "stale enrollment version cannot be approved");
        await officer.SetIdentityPhoto("SV1", new() { Frame = Jpeg(65) }, default);
        Check(Code(await officer.Approve("SV1", decision, default)) == "ReviewChanged", "changed official photo invalidates an already-open comparison");
        reference = await db.StudentIdentityPhotos.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV1");
        decision = new() { ProfileVersion = version, IdentityPhotoVersion = reference.Version, ConfirmCompared = true };
        var aiCallsBeforeReview = fake.Calls;
        Check(await lecturer.Approve("SV1", decision, default) is ForbidResult, "lecturer cannot approve a photo comparison");
        Check(Code(await student.Scan(new("invalid"), default)) == "QrExpired", "malformed QR rejected");
        fake.Vector = vector;
        var approved = await officer.Approve("SV1", decision, default);
        Check(approved is OkObjectResult && fake.Calls == aiCallsBeforeReview, "CBQL approves stored-photo comparison without student recapture or extra live inference");
        Check(Code(await officer.Approve("SV1", decision, default)) == "ProfileLocked", "approved global profile cannot be approved twice");
        Check((await student.MyResults(default)) is OkObjectResult && (await student.MyLessons(default)) is OkObjectResult, "student history and current lessons queries translate");
        // Thư cảnh báo chuyên cần chỉ được xếp hàng đợi, kiểm tra này không gửi đi đâu.
        var teaching = new TeachingManagementController(db,
            new AttendanceEmailNotifier(db, new EmailQueue(NullLogger<EmailQueue>.Instance)),
            new AttendanceDemoSettings());
        teaching.ControllerContext = lecturer.ControllerContext;
        Check(await teaching.FinalizeAttendance("BH", default) is NoContentResult
            && !await db.PhienDiemDanhs.AnyAsync(x => x.MaBuoiHoc == "BH" && x.DongLucUtc == null), "finalizing lesson also closes QR sessions atomically");
        Check(Code(await lecturer.Open("BH", new(10), default)) == "AttendanceFinalized", "finalized lesson cannot reopen attendance");

        // Sửa thủ công buổi đã chốt khi sinh viên xác nhận trực tiếp: bắt buộc lý do, lưu vết, tính lại cảnh báo.
        var trangThaiTruoc = (await db.ChiTietDiemDanhs.AsNoTracking().SingleAsync(x => x.MaBuoiHoc == "BH" && x.MaSinhVien == "SV1")).TrangThai;
        var trangThaiSau = trangThaiTruoc == "Vang" ? "CoMat" : "Vang";
        Check(await teaching.CorrectAttendance("BH", "SV1", new() { TrangThai = trangThaiSau, LyDo = "  " }, default) is BadRequestObjectResult,
            "correction without a reason is rejected");
        Check(await teaching.CorrectAttendance("BH", "SV1", new() { TrangThai = trangThaiSau, LyDo = "Sinh viên xác nhận trực tiếp" }, default) is NoContentResult,
            "lecturer corrects a finalized lesson with a reason");
        var vet = await db.LichSuSuaDiemDanhs.AsNoTracking().SingleAsync();
        var dangKy = await db.DanhSachSinhVienLops.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV1" && x.MaLopHocPhan == "LOP");
        Check(vet.TrangThaiCu == trangThaiTruoc && vet.TrangThaiMoi == trangThaiSau && vet.NguoiSua == "GV"
            && dangKy.TongSoBuoiVang == (trangThaiSau == "Vang" ? 1 : 0),
            "correction is audited and absence count recalculated");
        Check(await teaching.CorrectAttendance("BH", "SV1", new() { TrangThai = trangThaiSau, LyDo = "Sửa lại lần nữa" }, default) is ConflictObjectResult,
            "correction to the same status is rejected");
        db.BuoiHocs.Add(new() { MaBuoiHoc = "BH-CU", MaLichHoc = "LH", NgayHocCuThe = now.Date.AddDays(-20), TrangThaiBuoiHoc = "DaChot" });
        await db.SaveChangesAsync();
        Check(await teaching.CorrectAttendance("BH-CU", "SV1", new() { TrangThai = "CoPhep", LyDo = "Có giấy phép nộp muộn" }, default) is ConflictObjectResult,
            "lecturer cannot correct lessons older than 14 days");
        var teachingOfficer = new TeachingManagementController(db,
            new AttendanceEmailNotifier(db, new EmailQueue(NullLogger<EmailQueue>.Instance)),
            new AttendanceDemoSettings()) { ControllerContext = officer.ControllerContext };
        Check(await teachingOfficer.CorrectAttendance("BH-CU", "SV1", new() { TrangThai = "CoPhep", LyDo = "Có giấy phép nộp muộn" }, default) is NoContentResult,
            "academic staff may correct older lessons");

        // Gửi lại thư cảnh báo chỉ dành cho sinh viên đang bị cảnh báo; thư chỉ được xếp hàng đợi.
        var dangKySv1 = await db.DanhSachSinhVienLops.SingleAsync(x => x.MaSinhVien == "SV1" && x.MaLopHocPhan == "LOP");
        dangKySv1.TrangThaiCanhBao = "BinhThuong"; await db.SaveChangesAsync();
        Check(await teaching.ResendAttendanceWarning("LOP", "SV1", default) is ConflictObjectResult,
            "no warning email to resend for a student in good standing");
        dangKySv1.TrangThaiCanhBao = "CamThi"; dangKySv1.TongSoBuoiVang = 5; await db.SaveChangesAsync();
        Check(await teaching.ResendAttendanceWarning("LOP", "SV1", default) is OkObjectResult,
            "lecturer resends the current exam-ban warning");
        var teachingOther = new TeachingManagementController(db,
            new AttendanceEmailNotifier(db, new EmailQueue(NullLogger<EmailQueue>.Instance)),
            new AttendanceDemoSettings()) { ControllerContext = Controller("OTHER", RoleNames.GiangVien).ControllerContext };
        Check(await teachingOther.ResendAttendanceWarning("LOP", "SV1", default) is ForbidResult,
            "another lecturer cannot resend warnings for this class");

        // Tự chốt: buổi đã kết thúc được chốt; buổi tương lai và buổi còn phiên QR mở thì chờ.
        var ngayVn = ClassPeriods.BayGioVietNam().Date;
        db.BuoiHocs.AddRange(
            new BuoiHoc { MaBuoiHoc = "BH-XONG", MaLichHoc = "LH", NgayHocCuThe = ngayVn.AddDays(-2), TrangThaiBuoiHoc = "ChuaDienRa" },
            new BuoiHoc { MaBuoiHoc = "BH-KHONGDD", MaLichHoc = "LH", NgayHocCuThe = ngayVn.AddDays(-3), TrangThaiBuoiHoc = "ChuaDienRa" },
            new BuoiHoc { MaBuoiHoc = "BH-QRMO", MaLichHoc = "LH", NgayHocCuThe = ngayVn.AddDays(-1), TrangThaiBuoiHoc = "DangDienRa" },
            new BuoiHoc { MaBuoiHoc = "BH-SAU", MaLichHoc = "LH", NgayHocCuThe = ngayVn.AddDays(3), TrangThaiBuoiHoc = "ChuaDienRa" });
        db.PhienDiemDanhs.Add(new PhienDiemDanh { MaBuoiHoc = "BH-QRMO", QrTokenHash = "AUTO-FINALIZE-CHECK",
            MoLucUtc = DateTime.UtcNow, HetHanLucUtc = DateTime.UtcNow.AddMinutes(10) });
        // BH-XONG có phiên QR đã đóng (giảng viên có điểm danh); BH-KHONGDD không có gì.
        db.PhienDiemDanhs.Add(new PhienDiemDanh { MaBuoiHoc = "BH-XONG", QrTokenHash = "AUTO-FINALIZE-TAKEN",
            MoLucUtc = DateTime.UtcNow.AddDays(-2), HetHanLucUtc = DateTime.UtcNow.AddDays(-2).AddMinutes(10), DongLucUtc = DateTime.UtcNow.AddDays(-2) });
        await db.SaveChangesAsync();
        var finalizer = new AttendanceFinalizer(db, new AttendanceEmailNotifier(db, new EmailQueue(NullLogger<EmailQueue>.Instance)));
        var tuChot = await finalizer.FinalizeEndedAsync(DateTime.UtcNow, default);
        var trangThai = await db.BuoiHocs.AsNoTracking().Where(x => x.MaBuoiHoc.StartsWith("BH-XONG") || x.MaBuoiHoc == "BH-QRMO" || x.MaBuoiHoc == "BH-SAU")
            .ToDictionaryAsync(x => x.MaBuoiHoc, x => x.TrangThaiBuoiHoc);
        Check(trangThai["BH-XONG"] == "DaChot"
            && await db.ChiTietDiemDanhs.AnyAsync(x => x.MaBuoiHoc == "BH-XONG" && x.MaSinhVien == "SV1" && x.TrangThai == "Vang"),
            "ended lesson is finalized automatically and missing students marked absent");
        Check(!await db.ChiTietDiemDanhs.AnyAsync(x => x.MaBuoiHoc == "BH-KHONGDD")
            && await db.BuoiHocs.AnyAsync(x => x.MaBuoiHoc == "BH-KHONGDD" && x.TrangThaiBuoiHoc == "DaChot"),
            "lesson without any attendance taken is auto-finalized without recording anyone present or absent");
        Check(trangThai["BH-QRMO"] != "DaChot" && trangThai["BH-SAU"] != "DaChot" && tuChot >= 1,
            "auto-finalize waits for open QR sessions and future lessons");

        // One approved identity is reused across independent classes/lecturers.
        for (var n = 2; n <= 3; n++)
        {
            var teacherCode = n == 2 ? "GV2" : "GV";
            if (n == 2) db.GiangViens.Add(new() { MaGiangVien = teacherCode, HoTen = "Second lecturer" });
            db.BuoiHocs.Add(new() { MaBuoiHoc = $"BH{n}", NgayHocCuThe = now.Date, TrangThaiBuoiHoc = "ChuaDienRa",
                LichHoc = new() { MaLichHoc = $"LH{n}", MaPhong = "P",
                    LopHocPhan = new() { MaLopHocPhan = $"LOP{n}", MaHocKy = "HK", MaMonHoc = "MH", MaGiangVien = teacherCode } } });
            db.DanhSachSinhVienLops.Add(new() { MaSinhVien = "SV1", MaLopHocPhan = $"LOP{n}" });
        }
        await db.SaveChangesAsync();
        var globalProfile = await db.HoSoKhuonMats.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV1");
        for (var n = 2; n <= 3; n++)
        {
            var owner = Controller(n == 2 ? "GV2" : "GV", RoleNames.GiangVien);
            Check(await owner.ApprovalChallenge("SV1", default) is ForbidResult, $"class {n} lecturer uses officer approval without permission to approve again");
            var opened = Value<object>(await owner.Open($"BH{n}", new(10), default));
            var sid = (Guid)opened.GetType().GetProperty("sessionId")!.GetValue(opened)!;
            var classQr = Value<AttendanceQrResponse>(await owner.GetQr(sid, default));
            var classChallenge = Value<FaceChallengeResponse>(await student.Scan(new(classQr.QrToken), default));
            Check(await student.Confirm(new() { ChallengeId = classChallenge.ChallengeId, Frames = FreshFrames() }, default) is OkObjectResult, $"same approved face completes attendance in class {n}");
        }
        var after = await db.HoSoKhuonMats.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV1");
        Check(after.MaHoSo == globalProfile.MaHoSo && after.VectorJson == globalProfile.VectorJson
            && after.ApprovedAtUtc == globalProfile.ApprovedAtUtc && after.ApprovedBy == globalProfile.ApprovedBy
            && await db.HoSoKhuonMats.CountAsync(x => x.MaSinhVien == "SV1") == 1
            && await db.ChiTietDiemDanhs.CountAsync(x => x.MaSinhVien == "SV1" && (x.MaBuoiHoc == "BH2" || x.MaBuoiHoc == "BH3")) == 2,
            "two classes share exactly one unchanged profile and one approval");
        db.HoSoKhuonMats.Add(new() { MaHoSo = "FACE-SV2", MaSinhVien = "SV2", VectorJson = recognition.ProtectDescriptor(vector), ThoiGianCapNhat = DateTime.UtcNow,
            RegistrationPhotosProtected = photos.ProtectRegistration(RegistrationFrames()), ReviewVersion = Guid.NewGuid() });
        await db.SaveChangesAsync();
        await admin.SetIdentityPhoto("SV2", new() { Frame = Jpeg(70) }, default);
        var secondProfile = await db.HoSoKhuonMats.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV2");
        var secondReference = await db.StudentIdentityPhotos.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV2");
        Check(await admin.Approve("SV2", new() { ProfileVersion = secondProfile.ReviewVersion, IdentityPhotoVersion = secondReference.Version, ConfirmCompared = true }, default) is OkObjectResult
            && await db.HoSoKhuonMats.AnyAsync(x => x.MaSinhVien == "SV2" && x.ApprovedBy == "ADMIN" && x.ApprovedAtUtc != null), "Admin can approve and is recorded as the approving actor");
        Check(await admin.Revoke("SV2", default) is NoContentResult && await db.HoSoKhuonMats.AnyAsync(x => x.MaSinhVien == "SV1"), "Admin may revoke a specific global profile without affecting another student");
        var student2 = Controller("SV2", RoleNames.SinhVien);
        var firstRegistration = Value<FaceChallengeResponse>(await student2.EnrollmentChallenge(default));
        var callsBeforeConsent = fake.Calls;
        Check(Code(await student2.Enroll(new() { ChallengeId = firstRegistration.ChallengeId, Consent = true, Frames = RegistrationFrames() }, default)) == "ConsentRequired"
            && fake.Calls == callsBeforeConsent && await db.AttendanceChallenges.AnyAsync(x => x.Id == firstRegistration.ChallengeId && x.UsedAtUtc == null),
            "legacy client consent cannot silently enable newly retained registration photos");
        Check(await student2.Enroll(new() { ChallengeId = firstRegistration.ChallengeId, Consent = true, StoreReviewPhotosConsent = true, Frames = RegistrationFrames() }, default) is OkObjectResult, "new registration stores review images after live evidence succeeds");
        secondProfile = await db.HoSoKhuonMats.AsNoTracking().SingleAsync(x => x.MaSinhVien == "SV2");
        Check(secondProfile.RegistrationPhotosProtected != System.Text.Json.JsonSerializer.Serialize(RegistrationFrames())
            && photos.ReadRegistration(secondProfile.RegistrationPhotosProtected).Length == 3, "registration photos protected at rest and readable for authorized review");
        var returned = new FacePhotoReviewRequest { ProfileVersion = secondProfile.ReviewVersion, IdentityPhotoVersion = secondReference.Version, Note = "Ảnh đăng ký chưa khớp ảnh thẻ" };
        Check(Code(await admin.Reject("SV2", new() { ProfileVersion = secondProfile.ReviewVersion, IdentityPhotoVersion = secondReference.Version }, default)) == "RejectionReasonRequired", "returning a profile requires actionable reason");
        Check(await admin.Reject("SV2", returned, default) is OkObjectResult
            && await db.HoSoKhuonMats.AnyAsync(x => x.MaSinhVien == "SV2" && x.RejectedBy == "ADMIN" && x.RejectionReason == returned.Note), "photo rejection records actor and student-visible reason");
        var retryRegistration = Value<FaceChallengeResponse>(await student2.EnrollmentChallenge(default));
        Check(await student2.Enroll(new() { ChallengeId = retryRegistration.ChallengeId, Consent = true, StoreReviewPhotosConsent = true, Frames = [Jpeg(45), Jpeg(85), Jpeg(125)] }, default) is OkObjectResult,
            "student may resubmit only after staff returns profile");
        Check(Code(await admin.Approve("SV2", new() { ProfileVersion = returned.ProfileVersion, IdentityPhotoVersion = returned.IdentityPhotoVersion, ConfirmCompared = true }, default)) == "ReviewChanged",
            "old review cannot approve a resubmitted image set");
        // Exercise the actual downloaded ONNX graphs and native image decoding, independently of controller fakes.
        var repository = FindRoot();
        var modelPath = Path.Combine(repository, "backend", "QuanLySinhVien.Api", "Models", "Face");
        foreach (var pair in new[] { ("det_2.5g.onnx", 640), ("mobilenetv2_mcp.onnx", 112), ("MiniFASNetV2.onnx", 80) })
        {
            using var model = new InferenceSession(Path.Combine(modelPath, pair.Item1));
            var tensor = new DenseTensor<float>(new[] { 1, 3, pair.Item2, pair.Item2 });
            using var output = model.Run([NamedOnnxValue.CreateFromTensor(model.InputMetadata.Keys.First(), tensor)]);
            Check(output.All(x => x.AsTensor<float>().All(float.IsFinite)), "ONNX inference finite: " + pair.Item1);
            if (pair.Item1.StartsWith("det")) Check(output.Count == 9, "SCRFD output contract has nine heads");
            if (pair.Item1.StartsWith("mobilenet")) Check(output.First().AsTensor<float>().Length == 512, "MobileNetV2 outputs 512-dimensional embedding");
            if (pair.Item1.StartsWith("Mini")) Check(output.First().AsTensor<float>().Length == 3, "MiniFASNetV2 outputs three logits");
        }
        using var real = new FaceEvidenceService(new TestEnvironment { ContentRootPath = repository }, Options.Create(new FaceEvidenceOptions { ModelDirectory = modelPath }));
        string Blank(byte shade) { using var bitmap = new SKBitmap(400, 400); bitmap.Erase(new SKColor(shade, shade, shade)); using var image = SKImage.FromBitmap(bitmap); using var data = image.Encode(SKEncodedImageFormat.Jpeg, 80); return Convert.ToBase64String(data.ToArray()); }
        var blankPose = await real.InspectPoseAsync(Blank(0), default);
        Check(!blankPose.Usable && blankPose.Pose is null && blankPose.Code == "NoFaceDetected", "real SCRFD feedback rejects empty camera frame immediately");
        Check(!(await real.InspectPoseAsync("bad", default)).Usable, "live feedback rejects malformed image");
        try { await real.AnalyzeAsync([Blank(0), Blank(50), Blank(100)], "left", default); throw new Exception("Blank image accepted"); }
        catch (FaceEvidenceException e) { Check(e.Code == "NoFaceDetected", "real image decode and SCRFD reject blank camera evidence"); }
        try { await real.AnalyzeAsync(["bad", "other", "third"], "left", default); throw new Exception("Malformed image accepted"); }
        catch (FaceEvidenceException e) { Check(e.Code == "InvalidImage", "malformed image rejected without unhandled error"); }
        var samplePath = Path.Combine(repository, ".artifacts", "face-test.jpg");
        if (File.Exists(samplePath))
        {
            string FaceFrame(int quality) { using var image = SKImage.FromEncodedData(File.ReadAllBytes(samplePath)); using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality); return Convert.ToBase64String(data.ToArray()); }
            try { await real.AnalyzeAsync([FaceFrame(85), FaceFrame(88), FaceFrame(91)], "left", default); throw new Exception("Stationary test photo accepted"); }
            catch (FaceEvidenceException e) { Check(e.Code is "SpoofDetected" or "LivenessFailed", "real face photo reaches PAD/motion checks and is rejected"); }
        }
        Console.WriteLine($"{_count} attendance checks passed.");
    }
    private static string FindRoot()
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "backend", "QuanLySinhVien.Api"))) directory = directory.Parent;
        return directory?.FullName ?? throw new Exception("Run from repository root");
    }
    private sealed class Evidence(double[] vector) : IFaceEvidenceService
    {
        public Task<FacePoseObservation> InspectPoseAsync(string frame, CancellationToken ct) => Task.FromResult(new FacePoseObservation(true, "FaceReady", "OK", 0, .12));
        public double[] Vector = vector; public int Calls; public Func<Task>? BeforeReturn; public string? FailCode;
        public async Task<IReadOnlyCollection<double[]>> AnalyzeAsync(string[] frames, string direction, CancellationToken ct)
        { Calls++; if (BeforeReturn != null) await BeforeReturn(); if (FailCode != null) throw new FaceEvidenceException(FailCode, "test"); return [Vector, Vector, Vector]; }
    }
    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test"; public string ApplicationName { get; set; } = "Checks";
        public string ContentRootPath { get; set; } = ""; public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}



