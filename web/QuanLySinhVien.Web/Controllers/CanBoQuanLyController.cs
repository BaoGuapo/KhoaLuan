using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using QuanLySinhVien.Web.Models;
using QuanLySinhVien.Web.Services;

namespace QuanLySinhVien.Web.Controllers
{
    // Admin và CBQL cùng dùng trang Kế hoạch đào tạo; các trang còn lại chỉ dành cho CanBoQuanLy.
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
    public class CanBoQuanLyController : Controller
    {
        private readonly HttpClient _httpClient;
        private readonly ITeachingManagementApiClient _teachingApi;

        // Inject HttpClientFactory để khởi tạo kết nối API
        public CanBoQuanLyController(IHttpClientFactory httpClientFactory, ITeachingManagementApiClient teachingApi)
        {
            _teachingApi = teachingApi;
            _httpClient = httpClientFactory.CreateClient();
            _httpClient.BaseAddress = new Uri("https://localhost:7081/");
        }

        [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
        public IActionResult Index() => TrangChu();

        // 1. Trang chủ Cán bộ quản lý
        [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
        public IActionResult CanBoQuanLy() => TrangChu();

        // Admin dùng chung các trang CBQL nhưng về trang chủ quản trị của mình.
        private IActionResult TrangChu() =>
            RedirectToAction(User.IsInRole(RoleNames.Admin) ? "Admin" : "CanBoQuanLy", "Home");

        // 2. Trang Quản lý môn học (Lấy dữ liệu trực tiếp từ Backend API)
        [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
        public async Task<IActionResult> QuanLyMonHoc()
{
    var danhSachMonHoc = new List<MonHocViewModel>();
    try
    {
        var response = await _httpClient.GetAsync("api/MonHoc");
        if (response.IsSuccessStatusCode)
        {
            var content = await response.Content.ReadAsStringAsync();
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            danhSachMonHoc = JsonSerializer.Deserialize<List<MonHocViewModel>>(content, options) ?? new List<MonHocViewModel>();
        }
        else 
        {
            ViewBag.ErrorMessage = $"Lỗi từ API: Mã {response.StatusCode}. Chi tiết: {await response.Content.ReadAsStringAsync()}";
        }
    }
    catch (Exception ex)
    {
        ViewBag.ErrorMessage = $"Lỗi không thể kết nối tới Backend API: {ex.Message}";
    }

    return View(danhSachMonHoc);
}
        public IActionResult KeHoachDaoTao()
        {
   
            return View();
        }

        // 4. Trang Phân công lịch dạy (Bổ sung để sửa lỗi 404)
        [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
        public IActionResult PhanCongLichDay()
        {
            return View();
        }   

        // 5. Trang Mở cổng đăng ký cho Sinh viên
        [Authorize(Roles = RoleNames.Admin + "," + RoleNames.CanBoQuanLy)]
        public IActionResult MoCongDangKy()
        {
            return View();
        }
            // 6. Sửa điểm đã công bố (phòng đào tạo): chọn lớp, sửa điểm từng sinh viên kèm lý do, xem lịch sử sửa.
        public async Task<IActionResult> SuaDiem(string? maLop, string? q, CancellationToken ct)
        {
            var token = HttpContext.Session.GetString("AccessToken");
            if (token is null) return RedirectToAction("Login", "Account");

            if (string.IsNullOrWhiteSpace(maLop))
            {
                var classes = await SafeAsync(() => _teachingApi.GetPublishedGradeClassesAsync(token, ct));
                if (!classes.Succeeded) ViewBag.ErrorMessage = classes.Error;
                IEnumerable<PublishedGradeClassModel> list = classes.Value ?? [];
                if (!string.IsNullOrWhiteSpace(q))
                {
                    var key = q.Trim();
                    list = list.Where(x => x.MaLopHocPhan.Contains(key, StringComparison.OrdinalIgnoreCase)
                        || x.TenMonHoc.Contains(key, StringComparison.OrdinalIgnoreCase)
                        || x.MaMonHoc.Contains(key, StringComparison.OrdinalIgnoreCase)
                        || x.HoTenGiangVien.Contains(key, StringComparison.OrdinalIgnoreCase));
                }
                return View(new GradeAdjustmentPageViewModel { Lop = list.ToList(), TuKhoa = q });
            }

            var sheet = await SafeAsync(() => _teachingApi.GetGradeSheetAsync(token, maLop, ct));
            if (!sheet.Succeeded || sheet.Value is null)
            {
                TempData["Error"] = sheet.Error;
                return RedirectToAction(nameof(SuaDiem));
            }
            var history = await SafeAsync(() => _teachingApi.GetGradeAdjustmentsAsync(token, maLop, ct));
            if (!history.Succeeded) ViewBag.ErrorMessage = history.Error;
            return View(new GradeAdjustmentPageViewModel { BangDiem = sheet.Value, LichSu = history.Value ?? [] });
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DieuChinhDiem(string maLop, string maSinhVien, string? diem, string? lyDo, CancellationToken ct)
        {
            var token = HttpContext.Session.GetString("AccessToken");
            if (token is null) return RedirectToAction("Login", "Account");
            var text = diem?.Trim().Replace(',', '.');
            if (string.IsNullOrEmpty(text) || !decimal.TryParse(text, System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                TempData["Error"] = $"Điểm mới của sinh viên {maSinhVien} không phải là số.";
                return RedirectToAction(nameof(SuaDiem), new { maLop });
            }
            if (string.IsNullOrWhiteSpace(lyDo) || lyDo.Trim().Length < 5)
            {
                TempData["Error"] = "Cần ghi lý do sửa điểm (ít nhất 5 ký tự).";
                return RedirectToAction(nameof(SuaDiem), new { maLop });
            }
            var result = await SafeAsync(() => _teachingApi.AdjustPublishedGradeAsync(token, maLop, maSinhVien, value, lyDo.Trim(), ct));
            TempData[result.Succeeded ? "Success" : "Error"] = result.Succeeded
                ? $"Đã sửa điểm của {maSinhVien} thành {value:0.0}. Lần sửa đã được lưu vào lịch sử."
                : result.Error;
            return RedirectToAction(nameof(SuaDiem), new { maLop });
        }

        private static async Task<ApiResult<T>> SafeAsync<T>(Func<Task<ApiResult<T>>> action)
        {
            try { return await action(); }
            catch (HttpRequestException) { return new ApiResult<T>(false, default, "Không thể kết nối đến backend API."); }
            catch (TaskCanceledException) { return new ApiResult<T>(false, default, "Backend API phản hồi quá thời gian."); }
        }

        private static async Task<ApiResult> SafeAsync(Func<Task<ApiResult>> action)
        {
            try { return await action(); }
            catch (HttpRequestException) { return new ApiResult(false, "Không thể kết nối đến backend API."); }
            catch (TaskCanceledException) { return new ApiResult(false, "Backend API phản hồi quá thời gian."); }
        }
    }
}