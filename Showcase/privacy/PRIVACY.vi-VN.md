<p align="center">
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.en-US.md">English</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-CN.md">简体中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.zh-TW.md">繁體中文</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ja-JP.md">日本語</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ko-KR.md">한국어</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.de-DE.md">Deutsch</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fr-FR.md">Français</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.es-ES.md">Español</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pt-BR.md">Português (Brasil)</a><br>
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ru-RU.md">Русский</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.pl-PL.md">Polski</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.it-IT.md">Italiano</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.tr-TR.md">Türkçe</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.vi-VN.md"><strong>Tiếng Việt</strong></a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.id-ID.md">Bahasa Indonesia</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.th-TH.md">ไทย</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.ms-MY.md">Bahasa Melayu</a> ·
  <a href="https://github.com/GitRuozhi/TileWall/blob/main/Showcase/privacy/PRIVACY.fil-PH.md">Filipino</a>
</p>

# Thông báo Quyền riêng tư của TileWall

TileWall là trình khởi chạy ô ứng dụng miễn phí, mã nguồn mở dành cho Windows chạy cục bộ trên thiết bị của bạn. Ứng dụng không yêu cầu tài khoản hay đăng nhập, không có quảng cáo hay dữ liệu đo từ xa và không bao giờ gửi dữ liệu cá nhân cho nhà phát triển.

## 1. Dữ liệu cục bộ (Chỉ trong bộ nhớ / Chỉ trên ổ đĩa cục bộ)

- **Chỉ lưu trong bộ nhớ RAM — không bao giờ ghi ra ổ đĩa, ghi nhật ký hay tải lên:**
  - Nội dung và chấm thông báo ứng dụng được đọc khi bạn bật **Kết nối thông báo hệ thống** (chỉ đọc khi tường đang hiển thị).
  - Nội dung ô động Windows gốc được đọc khi bật **Hiệu ứng động ô Windows** (chỉ đọc khi tường đang hiển thị).
  - Ảnh chụp nền tạm thời dùng cho hiệu ứng làm mờ Acrylic (có thể chứa nội dung cửa sổ khác, chỉ dùng để hiển thị trực tiếp).
  - Các truy vấn tìm kiếm thành phố chưa xác nhận trong trang thời tiết.
- **Chỉ lưu trên ổ đĩa cục bộ (`%LOCALAPPDATA%\TileWall`) — không gửi cho nhà phát triển:**
  - Bố cục tường, nhóm, cài đặt, thùng rác ô đã bỏ ghim, hình ảnh tùy chỉnh cục bộ và bộ nhớ đệm biểu tượng.
  - Thông tin ứng dụng đã cài, lối tắt Start và màn hình nền, đường dẫn tệp/thư mục, ảnh tài khoản Windows và lịch sử cài đặt hệ thống (cho nhóm **Vừa xong**); bộ nhớ đệm nhập có thể chứa SID tài khoản Windows hiện tại và đường dẫn cục bộ.
  - Thành phố thời tiết bạn xác nhận thủ công cùng bộ nhớ đệm dự báo, và nhật ký chạy cục bộ (có thể chứa đường dẫn tệp và chi tiết lỗi).

## 2. Hoạt động mạng và dịch vụ bên thứ ba

- **Không theo dõi, không thu thập:** Không có quảng cáo, phân tích hay đo từ xa và không gửi dữ liệu về máy chủ của nhà phát triển.
- **Kiểm tra cập nhật (có thể tắt trong Cài đặt):** Khi bật **Tự động kiểm tra cập nhật**, bản Microsoft Store kiểm tra qua Windows `StoreContext`; các bản ngoài Store (EXE / Di động) gửi yêu cầu GET ẩn danh không cookie đến GitHub API (`api.github.com/repos/GitRuozhi/TileWall/releases/latest`, chỉ kèm `User-Agent: TileWall`), không gửi định danh cá nhân hay thiết bị và không tự động tải hay cài đặt. Dấu chấm cập nhật hệ thống ở thanh bên chỉ đọc trạng thái Windows Update cục bộ.
- **Thông tin địa lý và vị trí:** TileWall **chỉ tiếp nhận thông tin địa lý hoặc vị trí do người dùng tự nhập hoặc chọn thủ công, tuyệt đối không tự động lấy vị trí** (không dùng dịch vụ vị trí Windows, không suy đoán theo IP). Chỉ khi bạn tự thêm và xác nhận ô thời tiết, thành phố, mã hành chính hoặc mã trạm đã chọn mới được gửi tới nhà cung cấp thời tiết tương ứng (Visual Crossing Weather, UApiPro hoặc Deutscher Wetterdienst), và họ sẽ nhận được địa chỉ IP kết nối của bạn.
- **Truy cập do người dùng khởi tạo và thành phần Microsoft:** Kết nối bên ngoài chỉ diễn ra khi bạn nhấp ô web hoặc đường dẫn mạng. Trình cài đặt EXE chỉ tải `.NET` và `Windows App Runtime` từ Microsoft khi thiếu thành phần cần thiết. Về các thành phần Microsoft WinUI đi kèm, xem [thông báo thu thập dữ liệu WinUI](https://github.com/microsoft/microsoft-ui-xaml/blob/main/privacy.md).

## 3. Chia sẻ, lưu giữ và xóa dữ liệu

- **Xuất và chia sẻ:** Gói tường (ZIP) bạn xuất có thể chứa đường dẫn mục tiêu, URL và ảnh tùy chỉnh mà không mã hóa bổ sung; vị trí và bộ nhớ đệm thời tiết tự động bị loại trừ khi xuất. Hãy kiểm tra gói tường và nhật ký trước khi chia sẻ.
- **Lưu giữ:** Dữ liệu cục bộ được lưu tại `%LOCALAPPDATA%\TileWall` và được giữ lại sau khi gỡ cài đặt để khôi phục khi cài lại hoặc nâng cấp.
- **Xóa hoàn toàn:** Bạn có thể đặt lại trong Cài đặt hoặc thoát hoàn toàn TileWall rồi xóa thư mục `%LOCALAPPDATA%\TileWall` để xóa toàn bộ dữ liệu cục bộ. Các bản sao đã xuất hoặc chia sẻ ra ngoài cần được bạn tự quản lý.
- **Liên hệ:** Email `ilygalley@outlook.com` · Trang dự án: https://github.com/GitRuozhi/TileWall · Cập nhật lần cuối: 2026-12-31
