# Thiết kế: Dự báo Cuối Ca Đơn giản (`Live Shift Forecast`) — Phương án A

## 1. Mục tiêu & Lý do
- Giúp người vận hành và quản lý chuyền (**MMAPI120 + MMAPI110**) biết sớm ngay trên màn hình chính:
  1. **Sản lượng cuối ca dự kiến** theo tốc độ hiện tại so với khung mục tiêu **2,700–3,500 tấm/ca** (tính cho **tổng cả 2 máy**).
  2. **Tỷ lệ NG% cuối ca dự kiến** để phát hiện sớm ca có nguy cơ trượt mục tiêu sản lượng hoặc vượt ngưỡng lỗi (`2%` Cảnh báo, `5%` Nghiêm trọng).
- Tách bạch hoàn toàn khỏi bộ lọc bảng DataGrid: ngay cả khi người vận hành đang lọc `NG Only`, `PMNT`, `Chỉ M1`, hay xem lịch sử 15 ngày trên 5 thẻ KPI phía trên, dải dự báo vẫn luôn phản ánh **ca đang chạy hiện tại**.

## 2. Mục tiêu không làm (Non-Goals) & Giới hạn
- Không xây dựng mô hình thống kê phức tạp (Holt-Winters, hồi quy, hay dự đoán thời gian dừng máy theo lịch nghỉ giải lao).
- Không truy vấn lại SQLite cho thanh dự báo ở mỗi nhịp poll 2 giây; tính trực tiếp trên tập `DisplayState.AllUnits` đã nạp trong RAM.
- Không thêm cửa sổ hay tab mới; chỉ gắn 1 dải thông tin gọn ở đầu workspace.

## 3. Các phương án đã cân nhắc & Lựa chọn
- **Phương án A (Đã chọn):** Thêm **1 dải Live Shift Forecast mảnh** ngay dưới hàng 5 thẻ KPI trong `Grid.Row="1"` của `MainWindow.xaml` + đồng bộ lại mục tiêu ca mặc định toàn app từ `15,000` (hiện đang lệch thực tế) về **2,700–3,500 tấm/ca**.
  - *Lý do chọn:* Tách biệt rõ ràng "số theo bộ lọc hiện tại" (5 thẻ trên) với "dự báo toàn ca hiện tại" (dải dưới), đủ chỗ hiển thị rõ tốc độ (`tấm/h`), thời gian đã chạy, sản lượng dự báo kèm badge `2,700–3,500`, và NG% dự báo.
- **Phương án B (Loại):** Nhúng chữ dự báo nhỏ vào góc Thẻ 1 (`TOTAL UNITS`) và Thẻ 4 (`DEFECT RATE`).
  - *Lý do loại:* Chiều rộng nhãn góc Thẻ 1 đang bị giới hạn (`MaxWidth="136"`), dễ rối khi Thẻ 1 đang hiện số liệu của 15 ngày hoặc đang lọc 1 máy/1 mã PMNT trong khi dự báo lại tính cho cả ca.
- **Phương án C (Loại):** Chỉ hiển thị trong Tab Biểu đồ hoặc Báo cáo.
  - *Lý do loại:* Màn hình chính luôn mở bảng Log realtime; ẩn sang tab khác làm mất tác dụng cảnh báo sớm cho vận hành.

## 4. Kiến trúc, Công thức & Trường hợp biên

### 4.1. Cấu hình mục tiêu trong `TuningOptions` (`OTPSoftware.Core/Models/ConfigurationModels.cs`)
- Bổ sung 2 thuộc tính JSON tùy chọn (tương thích ngược hoàn toàn với `config/settings.json` hiện có):
  - `ShiftTargetMin` (`shiftTargetMin`): mặc định **`2700`**, clamp `[100, 1_000_000]`.
  - `ShiftTargetMax` (`shiftTargetMax`): mặc định **`3500`**, clamp `[ShiftTargetMin, 1_000_000]` (bảo đảm `ShiftTargetMax >= ShiftTargetMin`).
- Đồng bộ mục tiêu toàn app:
  - Thẻ 1 `TOTAL UNITS` (`MainViewModel.Filtering.cs` -> `ApplyLocalizedKpiText`) dùng `_tuning.ShiftTargetMax` (mặc định `3,500`) thay cho hằng số `15000`.
  - Báo cáo ca / ngày (`MainViewModel.Reports.cs` và mặc định `ShiftReportRequest.ShiftTarget`) dùng `_tuning.ShiftTargetMax` cho ca (`3,500`) và `_tuning.ShiftTargetMax * 2` cho ngày (`7,000`) thay cho `15,000` / `30,000`.
  - Cập nhật 2 assert cũ trong `KpiAndHourlyTrendP1Tests.cs` và `ShiftFilterAndMainUiP3Tests.cs` đang đối chiếu chuỗi `"15,000"`.

### 4.2. Dịch vụ tính toán thuần trong Core (`ShiftForecastService` + `ShiftForecastModels.cs`)
- Tái sử dụng `IExportService.GetShiftWindow(localNow, dayStartHour, dayStartMinute, nightStartHour, nightStartMinute)` để xác định ca đang chạy (`DAY` 08:30–20:30 hoặc `NIGHT` 20:30–08:30).
- Thời gian ca:
  - `shiftEndExclusive = shiftWin.EndTime.AddTicks(1)`
  - `totalShiftHours = (shiftEndExclusive - shiftWin.StartTime).TotalHours` (12.0h với cấu hình mặc định).
  - `elapsed = Clamp(localNow - shiftWin.StartTime, TimeSpan.Zero, shiftEndExclusive - shiftWin.StartTime)`
  - `elapsedHours = elapsed.TotalHours`, `remainingHours = Math.Max(0.0, totalShiftHours - elapsedHours)`.
- Quét 1 vòng `AllUnits` (chi phí O(N), không cấp phát collection phụ), lọc các unit có `ts >= shiftWin.StartTime && ts <= shiftWin.EndTime`:
  - `ActualTotal`, `ActualNg`
  - Cửa sổ gần đây 60 phút trong ca (`effectiveRecentStart = Max(shiftWin.StartTime, localNow.AddMinutes(-60))`): `RecentTotal`, `RecentNg` (cho các unit `ts >= effectiveRecentStart && ts <= shiftWin.EndTime`).
- Quy tắc dự báo & xử lý biên:
  - **Giai đoạn khởi động đầu ca (`WarmingUp`):** khi `elapsed.TotalMinutes < 15.0` và `remainingHours > 0`:
    - Tránh ngoại suy phóng đại nhiễu (VD: chạy 5 tấm trong 1 phút đầu ra 3,600+ tấm/ca, hoặc tấm đầu tiên bị NG thành 100% NG).
    - Giữ `IsWarmingUp = true`, cả `VolumeVerdict` và `NgVerdict` đều ở trạng thái `Pending` (`#94A3B8`), UI hiển thị `--` ở 2 ô dự báo kèm nhãn *Đang lấy mẫu (còn X phút)*; vẫn báo `ActualTotal`, `CurrentRatePerHour` thực tế và số liệu hiện có trong Tooltip.
  - **Khi ca vừa kết thúc (`remainingHours <= 1e-6`):**
    - `ProjectedEndTotal = ActualTotal`, `ProjectedNgRatePercent = CurrentNgRatePercent`.
  - **Giai đoạn chạy ổn định (`elapsed.TotalMinutes >= 15.0`):**
    - Tốc độ trung bình từ đầu ca: `CurrentRatePerHour = ActualTotal / elapsedHours` (bằng `0` nếu `ActualTotal == 0`).
    - Sản lượng dự kiến cuối ca: `ProjectedEndTotal = Math.Max(ActualTotal, (int)Math.Round(CurrentRatePerHour * totalShiftHours, MidpointRounding.AwayFromZero))`.
    - Nếu `ActualTotal == 0`: `ProjectedEndTotal = 0` (`BelowTarget` đỏ để cảnh báo ca chưa chạy/dừng lâu), còn ô NG% cuối ca hiển thị `--` (`NgVerdict = Pending`, tránh hiện giả tạo "0.00% Bình thường").
    - Phần sản lượng còn lại dự kiến: `projectedRemaining = Math.Max(0, ProjectedEndTotal - ActualTotal)`.
    - **Ước tính NG% cuối ca (khi `ActualTotal > 0`):** lấy `futureNgRatio = RecentTotal >= 20 ? (double)RecentNg / RecentTotal : actualNgRatio` (nếu 60 phút gần nhất đủ `>= 20` tấm thì dùng xu hướng NG 60 phút gần nhất cho phần ca còn lại để cảnh báo sớm khi chất lượng bắt đầu trượt; nếu `< 20` tấm thì dùng `actualNgRatio` lũy kế từ đầu ca để không bị nhiễu bởi mẫu nhỏ):
      $$\text{ProjectedNgRatePercent} = \text{Clamp}\left(\frac{\text{ActualNg} + \text{projectedRemaining} \times \text{futureNgRatio}}{\text{ProjectedEndTotal}} \times 100,\ 0,\ 100\right)$$
    - Tốc độ cần thiết cho phần ca còn lại (hiện trong Tooltip): `RequiredRateForMin`, `RequiredRateForMax`.
- Phân loại trạng thái & màu sắc:
  - **Sản lượng (`ShiftForecastVolumeVerdict`):**
    - `Pending` (đang lấy mẫu `< 15 phút`): Trung tính `#94A3B8` (*Đang lấy mẫu...*)
    - `MeetsOrExceedsMax` (`>= 3,500`): Xanh lá `#34D399` (*Đạt ≥ 3,500*)
    - `WithinTargetBand` (`2,700–3,499`): Cyan `#38BDF8` (*Đạt 2,700–3,500*)
    - `BelowMin` (`< 2,700`): Đỏ `#F87171` (*Thiếu < 2,700*)
  - **Tỷ lệ NG (`ShiftForecastNgVerdict`):** `Pending` (đang lấy mẫu hoặc `ActualTotal == 0`) màu `#94A3B8`; khi có dữ liệu ổn định dùng chung ngưỡng 2% / 5% của app (`< 2%` Bình thường `#34D399`, `2%–5%` Cảnh báo `#FBBF24`, `>= 5%` Nghiêm trọng `#F87171`).

### 4.3. Giao diện `MainWindow.xaml` & Vòng đời cập nhật (`MainViewModel`)
- Gói hàng 5 KPI Cards và dải `bdrShiftForecast` chung vào `<StackPanel Grid.Row="1" Margin="0,0,0,8">` để **không làm dịch chuyển `Grid.Row` 2..5**.
- Bố cục dải `bdrShiftForecast` (chiều cao ~34–38px, nền `SurfaceCardBrush`, viền trái `AccentCyanBrush` 3px, phông số `TabularTextStyle`):
  - **Trái:** Badge tên ca (`Ca Ngày` / `Ca Đêm`) + thời gian đã chạy (`4.5h / 12h`).
  - **Giữa-trái:** Thực đạt ca (`1,240 tấm`) • Tốc độ (`276 tấm/h`).
  - **Giữa-phải:** Dự báo cuối ca (`~3,310 tấm`) + Pill trạng thái mục tiêu (`Đạt 2,700–3,500`).
  - **Phải:** NG% cuối ca (`~1.45%`) + Pill trạng thái NG (`Bình thường`).
  - **Tooltip trên toàn dải:** hiển thị khung giờ ca, thời gian còn lại, tốc độ hiện tại vs 60 phút gần nhất, khoảng mục tiêu `2,700–3,500`, tốc độ cần thiết phần ca còn lại để đạt 2,700 / 3,500, và NG% hiện tại vs NG% 60 phút gần nhất.
- **Tần suất cập nhật:**
  - Cập nhật tức thì mỗi khi dữ liệu thay đổi (`ApplyComputedMetrics` / `DisplayState.Cleared` / khởi tạo), và khi đổi ngôn ngữ chỉ format lại từ kết quả đã cache (giống cơ chế `_lastComputedStats`).
  - Trong vòng lặp `ProcessRealtimeBatch`: nếu không có bản ghi mới (`hasNewUnits == false`), vẫn cho phép cập nhật lại mỗi **30 giây** theo `TimeProvider` để tốc độ và dự báo tự giảm đúng theo thời gian thực khi chuyền dừng/nghỉ.
- **Đa ngôn ngữ:** Bổ sung đầy đủ key `Forecast_*` với số lượng placeholder khớp 100% ở `Strings.en.xaml`, `Strings.vi.xaml`, `Strings.zh.xaml`.

## 5. Phạm vi để lại cho bước lập kế hoạch & cài đặt
- Đặt tên cụ thể các XAML resources/properties trong `MainViewModel.Forecast.cs` (partial class riêng để giữ `MainViewModel.Filtering.cs` gọn).
- Cấu trúc chi tiết các test case trong `ShiftForecastTests.cs` (warmup, đủ điều kiện `<2700` / `2700..3500` / `>=3500`, NG% tăng ở 60p gần nhất vs fallback `<20` mẫu, giao ca ngày/đêm, lịch sử 15 ngày không làm nhiễu ca hiện tại, ngôn ngữ EN/VI/ZH).
