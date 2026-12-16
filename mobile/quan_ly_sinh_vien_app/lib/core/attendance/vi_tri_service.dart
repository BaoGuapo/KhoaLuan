import 'package:geolocator/geolocator.dart';

/// Không lấy được vị trí để điểm danh; [message] là lời nhắc hiện cho sinh viên.
class ViTriException implements Exception {
  const ViTriException(this.message);
  final String message;
  @override
  String toString() => message;
}

/// Lấy vị trí thiết bị cho lượt điểm danh.
///
/// Điểm danh bắt buộc có vị trí: tắt định vị, từ chối quyền, hết giờ hoặc sai
/// số quá lớn đều ném [ViTriException] để màn hình quay lại bước quét QR.
class ViTriService {
  const ViTriService();

  static const Duration _hetGio = Duration(seconds: 10);

  /// Khớp `CampusLocation:SaiSoToiDaMet` mặc định của backend.
  static const double saiSoToiDaMet = 200;

  /// Trả về map đúng dạng `ViTriRequest` của API.
  Future<Map<String, Object?>> layViTri() async {
    if (!await Geolocator.isLocationServiceEnabled()) {
      throw const ViTriException(
        'Định vị (GPS) đang tắt. Hãy bật vị trí rồi quét lại mã QR.',
      );
    }
    var quyen = await Geolocator.checkPermission();
    if (quyen == LocationPermission.denied) {
      quyen = await Geolocator.requestPermission();
    }
    if (quyen == LocationPermission.denied ||
        quyen == LocationPermission.deniedForever) {
      throw const ViTriException(
        'Ứng dụng chưa được cấp quyền vị trí. Hãy cho phép truy cập vị trí rồi quét lại mã QR.',
      );
    }
    final Position viTri;
    try {
      viTri = await Geolocator.getCurrentPosition(
        locationSettings: const LocationSettings(
          accuracy: LocationAccuracy.high,
          timeLimit: _hetGio,
        ),
      );
    } catch (_) {
      throw const ViTriException(
        'Không lấy được vị trí. Hãy ra chỗ thoáng, bật định vị chính xác rồi quét lại mã QR.',
      );
    }
    if (viTri.accuracy > saiSoToiDaMet) {
      throw ViTriException(
        'Vị trí chưa đủ chính xác (sai số khoảng ${viTri.accuracy.round()} m). '
        'Hãy bật định vị chính xác, ra chỗ thoáng rồi quét lại mã QR.',
      );
    }
    return {
      'viDo': viTri.latitude,
      'kinhDo': viTri.longitude,
      'doChinhXacMet': viTri.accuracy,
    };
  }
}
