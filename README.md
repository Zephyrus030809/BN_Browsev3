Aurelius

[![Release](https://img.shields.io/github/v/release/Zephyrus030809/BN_Browsev3)](https://github.com/Zephyrus030809/BN_Browsev3/releases)
[![Downloads](https://img.shields.io/github/downloads/Zephyrus030809/BN_Browsev3/total)](https://github.com/Zephyrus030809/BN_Browsev3/releases)

Trình duyệt web hoạt động **100% cục bộ (local)** cho Windows — tích hợp chặn quảng cáo gốc bằng adblock-rust, bắt và tải media chuẩn thời lượng, cùng giao diện Liquid Glass tối ưu hiệu năng.

Phát triển tiếp từ nền tảng BN_Browse *

Vì sao làm Aurelius?

Aurelius được xây dựng để giải quyết các bất tiện thường gặp khi duyệt web và tải nội dung hằng ngày:

- Chặn quảng cáo nhưng không làm nặng máy: Dùng lõi lọc viết bằng Rust thay vì chạy script lọc nặng trên UI thread, giữ độ mượt và 1% low FPS ổn định.
- Tải video/file không bị lỗi thời lượng: Tự động giữ thông số phiên truy cập và chuẩn hóa lại tệp đầu ra bằng FFmpeg cục bộ, tránh tình trạng video dài nhiều phút nhưng trình phát Windows chỉ nhận vài giây.
- Hoàn toàn local: Không telemetry, không đồng bộ đám mây bắt buộc, không gửi lịch sử duyệt web hay dấu trang ra máy chủ bên ngoài.

## Tính năng chính

- **Chặn quảng cáo gốc (`adblock-rust` FFI):** Kết nối trực tiếp lõi `brave/adblock-rust` qua `bn_adblock.dll`, tổ chức thành **6 tầng bộ lọc** (Default/EasyList, Privacy, First-Party & Regional, Unbreak, Fanboy/Cookie Annoyances, Custom Rules). Bộ lọc được biên dịch sẵn thành binary FlatBuffer (`engine_v1.bnab`) giúp khởi động nhanh và hoán đổi cấu hình tức thì (atomic swap).
- **Bắt luồng & Tải media đa luồng:** Tự động nhận diện luồng `.mp4`, `.m3u8`, `.mpd`, `.webm`, giữ nguyên `Cookie`, `Referer`, `User-Agent` của phiên hiện tại; tích hợp `PreviewDetector` để lọc video xem trước và remux cục bộ qua `FFmpeg` / `yt-dlp`.
- **Giao diện Liquid Glass & 2 chủ đề:** Thiết kế kính mờ bằng HLSL shader kết hợp chụp nền tối ưu cho WebView2, đi kèm hai giao diện **Tối (Dark)** và **Sáng Trắng–Cam (Light Orange)**.
- **Trải nghiệm cửa sổ chuẩn Windows 11:** Hỗ trợ vùng kéo thả tự nhiên trên thanh trên, tách biệt rõ chế độ **Phóng to (Maximize)** không che thanh Taskbar và chế độ **Toàn màn hình video HTML5** phủ kín màn hình.
- **Dấu trang dạng "hộp nhiều ngăn":** Quản lý dấu trang theo từng thư mục độc lập, đồng bộ hai chiều trực tiếp với nút ngôi sao (`Ctrl + D`) và lưu trữ trong SQLite cục bộ.
- **Hỗ trợ đăng nhập OAuth ổn định:** Mở cửa sổ pop-up đăng nhập riêng dùng chung `CoreWebView2Environment` (giữ nguyên cookie và phiên đăng nhập cho Google, X, GitHub...).

## Cài đặt nhanh

1. Tải bản phát hành mới nhất (`.zip`) tại trang **[Releases](https://github.com/Zephyrus030809/BN_Browsev3/releases)**.
2. Giải nén vào một thư mục bất kỳ trên máy.
3. Mở tệp thực thi chính để sử dụng ngay (không cần cài đặt).

> **Yêu cầu hệ thống:** Windows 10/11 (64-bit), Microsoft Edge WebView2 Runtime (có sẵn trên Windows 11) và [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) nếu dùng bản build không đóng gói kèm runtime.

## Cấu trúc dự án

```text
├── Core/
│   ├── Adblock/        # FilterManager & P/Invoke sang bn_adblock.dll
│   ├── Bookmarks/      # Quản lý dấu trang nhiều ngăn (SQLite)
│   ├── Configuration/  # Quản lý đường dẫn hồ sơ & di chuyển dữ liệu
│   ├── Diagnostics/    # Log chẩn đoán & đo tốc độ khởi động
│   ├── Media/          # Phát hiện luồng & nhận diện video preview
│   ├── Navigation/     # Pop-up OAuth & công cụ điều hướng
│   └── UI/             # Chụp nền tối ưu cho Liquid Glass trên WebView2
├── Filters/            # Bộ lọc 6 tầng & binary FlatBuffer đã biên dịch
├── Themes/             # Giao diện Dark & Light Orange
├── Tools/              # bn_adblock.dll và công cụ media cục bộ
└── native/
    └── bn_adblock_ffi/ # Mã nguồn Rust FFI (C-ABI) cho adblock-rust
