# LocalSync

Ứng dụng đồng bộ đám mây (Google Drive & OneDrive) dạng Windows `.exe` độc lập, xây dựng bằng C# / .NET 8 WinForms + WebView2, hoạt động gọn ở khay hệ thống (System Tray).

## Tính năng chính
- **Giao diện Kính mờ macOS Pastel**: cửa sổ không viền bo góc, 3 nút điều khiển tròn bên phải, chế độ Sáng/Tối.
- **Khay hệ thống thông minh**: popup thu gọn theo vị trí taskbar, tự co chiều cao theo số cặp thư mục, icon đổi màu theo trạng thái (nghỉ, đang đồng bộ, tạm dừng, lỗi).
- **Đa tài khoản Google Drive & OneDrive**: đăng nhập OAuth qua trình duyệt, tự lấy tên/email/dung lượng tài khoản để hiển thị, hỗ trợ cấu hình Client ID riêng mã hóa bằng Windows DPAPI.
- **Đồng bộ linh hoạt & bền bỉ**: 5 chế độ (`two_way`, `upload`, `download`, `copy_up`, `copy_down`), bộ lọc loại trừ chung/riêng, giới hạn băng thông, theo dõi thay đổi cục bộ nhẹ nền và bộ hẹn giờ tự chủ ngay trong ứng dụng (không phụ thuộc Task Scheduler).
- **Tối ưu sao lưu tệp lớn**: mảnh tải lên 64 MB cho Google Drive, gom truy vấn danh sách, tự thử lại khi mạng chập chờn và khóa theo đúng tiến trình đang sống cho các lượt sao lưu dài nhiều giờ.

## Dữ liệu ứng dụng
- Cấu hình và bộ lọc: `%LOCALAPPDATA%\LocalSync\data\` (lịch sử đồng bộ chỉ lưu trong RAM của phiên chạy, tự xóa khi tắt app).
- Thông tin Client ID riêng (mã hóa DPAPI): `%LOCALAPPDATA%\LocalSync\data\google-oauth.dat`
- Thành phần đồng bộ độc lập (nếu cài trong app): `%LOCALAPPDATA%\LocalSync\bin\`
- Cấu hình đăng nhập đám mây: `%APPDATA%\rclone\rclone.conf`

## Tùy chọn dòng lệnh
- `LocalSync.exe`: mở cửa sổ chính + biểu tượng khay hệ thống.
- `LocalSync.exe --tray`: khởi động thu gọn ở khay hệ thống.
- `LocalSync.exe --settings`: mở thẳng mục Cài đặt.

## Build từ mã nguồn
Yêu cầu `.NET 8 SDK` (hoặc mới hơn hỗ trợ target `net8.0-windows`) và `Microsoft Edge WebView2 Runtime`.

```powershell
dotnet publish LocalSync.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
```
