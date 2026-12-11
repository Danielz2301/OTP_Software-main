# Thiết kế chi tiết: Cửa sổ Sức khỏe Hệ thống (`System Health`) — Phương án A

## 1. Mục tiêu & Lý do
- Đưa toàn bộ các chỉ số vận hành 24/7 vốn đang ẩn trong log hoặc nội bộ bộ nhớ (`WorkingSet`/GC, RAM units & evicted count, số `FileSystemWatcher`, dung lượng SQLite `.db`/WAL/SHM & trạng thái queue ghi, độ trễ đọc SMB & bộ đếm timeout/unreachable theo máy/luồng, trạng thái circuit breaker host camera/SMB, và 40 dòng cuối của `gui-error.log`) ra một cửa sổ chuyên dụng đọc trực tiếp.
- Phù hợp vận hành máy offline 24/7: **0 tải CPU/I/O khi cửa sổ đóng**, chỉ cập nhật định kỳ mỗi 2 giây khi người vận hành mở cửa sổ, đồng bộ hoàn toàn với mô hình `ShiftHeatmapWindow` và `ErrorTrendChartWindow`.

## 2. Mục tiêu không làm (Non-Goals) & Giới hạn
- Không gửi cảnh báo ra mạng ngoài hay thêm database/bảng mới để lưu lịch sử latency dài hạn.
- Không đọc ngược file log cũ để khôi phục độ trễ/timeout trước lúc khởi động app — bộ đếm I/O SMB (`PollCount`, `TimeoutCount`, `UnreachableCount`, `LastLatencyMs`, `MaxLatencyMs`, `AvgLatencyMs`) bắt đầu từ khi phiên `BackgroundMonitorService` hiện tại chạy.
- Không làm nặng luồng chính UI: các thao tác I/O cục bộ (`FileInfo.Length`, đọc đuôi `gui-error.log`) đều chạy trên background thread.

## 3. Lựa chọn phương án & Kiến trúc
- **Phương án đã chọn (Phương án A):** Cửa sổ modeless riêng `SystemHealthWindow` quản lý qua `TrackedWindowSlot<SystemHealthWindow>` trong `WpfDialogService` (kích hoạt lại nếu đã mở, dọn timer + event handler sạch sẽ khi đóng).
- **Lý do các phương án khác bị loại:** Đặt thêm tab bên trong `MainWindow` Row 4 (Phương án B) che khuất bảng log realtime `dgResults` trong khi vận hành xưởng thường vừa xem bảng log vừa theo dõi độ trễ/mất kết nối máy.
- **Mở cửa sổ từ đâu:** Thêm nút nhỏ gọn `btnSystemHealth` ở thanh footer [MainWindow.xaml](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/MainWindow.xaml#L2160-L2183) (ngay cạnh nút làm mới camera `btnRefreshCameraHealth`), gắn `OpenSystemHealthCommand`.

## 4. Thành phần kỹ thuật & Hợp đồng dữ liệu

### 4.1. Core Telemetry Models (`OTPSoftware.Core/Models/SystemHealthModels.cs`)
- `MachineIoHealthStatus` (`Idle`, `Healthy`, `Slow`, `Timeout`, `Unreachable`, `Error`):
  - Quy tắc phân loại:
    - Nếu là lần đọc thực tế bị `TimedOut` -> `Timeout`.
    - Nếu là lần đọc thực tế (hoặc circuit breaker đang mở) báo `Unreachable` -> `Unreachable`.
    - Nếu có lỗi I/O khác (`!string.IsNullOrEmpty(LastError)`) -> `Error`.
    - Nếu chưa từng có lần đọc dữ liệu thực tế (`PollCount == 0`, hoặc file `UnLoad_1.log` tự suy diễn không tồn tại trên đĩa `missingUnloadedFile == true`) -> `Idle`.
    - Nếu `LastLatencyMs >= SlowServerWarnSec * 1000` -> `Slow`; ngược lại -> `Healthy`.
- `MachineIoHealthSnapshot`:
  - `Machine`, `StreamKind` (`"OTP"` / `"UnLoad"`), `Path`, `IsUnc`, `Status`, `LastLatencyMs`, `MaxLatencyMs`, `AvgLatencyMs`, `PollCount`, `TimeoutCount`, `UnreachableCount`, `ErrorCount`, `LastSuccessLocal`, `LastFailureLocal`, `LastError`.
- `CameraHostCircuitSnapshot`:
  - `HostName`, `IsOpen`, `RemainingCooldownSec`, `LastSuccessfulProbeLocal`.
- `SystemHealthSnapshot`:
  - `CapturedAtLocal`
  - Memory & Watchers: `WorkingSetMb`, `ManagedHeapMb`, `RamUnitsCount`, `RamEvictedCount`, `ActiveWatchersCount`
  - SQLite & Persistence Queue: `DatabasePath`, `DbSizeBytes`, `WalSizeBytes`, `ShmSizeBytes`, `TotalStorageBytes`, `DatabaseGeneration`, `DroppedBatchCount`, `DroppedRecordCount`, `IsHistoryDirty`
  - Collections: `IReadOnlyList<MachineIoHealthSnapshot> MachineStreams`, `IReadOnlyList<CameraHostCircuitSnapshot> HostCircuits`, `IReadOnlyList<string> RecentLogLines`, `string ErrorLogPath`

### 4.2. Nguồn thu thập số liệu (Tái sử dụng lớp hiện có)
1. **`CameraImageService` ([CameraImageService.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.Core/Services/CameraImageService.cs#L46-L50)):**
   - Thêm `public IReadOnlyList<CameraHostCircuitSnapshot> GetHostCircuitSnapshots()`: duyệt hợp các host trong `_unreachableHostUntilTick` và `_lastSuccessfulProbeTick`, đọc giờ hiện tại qua `_timeProvider.GetUtcNow()` để tính `IsOpen` và `RemainingCooldownSec` (làm tròn `Math.Max(0.0, (blockedUntilTick - nowUtcTicks) / TimeSpan.TicksPerSecond)`), sắp xếp theo `IsOpen DESC` rồi `HostName ASC`.
2. **`BackgroundMonitorService` ([BackgroundMonitorService.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/Services/BackgroundMonitorService.cs#L621-L1135)):**
   - Thêm bộ tích lũy thread-safe theo `(Machine, StreamKind, Path)` dùng `_timeProvider.GetTimestamp()` / `_timeProvider.GetElapsedTime(...)`; khi `Path` cấu hình của một máy thay đổi, bộ tích lũy cho khóa `(Machine, StreamKind)` đó được reset sạch theo `Path` mới.
   - **Phân tách chế độ đọc (giải quyết lệch độ trễ & skip 0ms):**
     - Chỉ cập nhật `LastLatencyMs`, `AvgLatencyMs`, `MaxLatencyMs`, `PollCount` và ngưỡng `Slow` từ các lần đọc **incremental realtime thực sự có I/O** (`!isFullLoad && !isIncrementalCatchUp`), tránh việc nạp lịch sử 15 ngày kéo vọt `MaxLatencyMs` / `AvgLatencyMs`. Các lần nạp đầy/catch-up thất bại vẫn có thể cập nhật `LastError` / `LastFailureLocal`.
     - Các nhánh thoát sớm ~0ms không thực hiện SMB I/O (`IsHostCircuitOpen` và `!_inFlightStates.TryAdd`) **không** cộng vào `LastLatencyMs` / `AvgLatencyMs`, và **không** cộng dồn `PollCount` / `UnreachableCount` / `TimeoutCount` mỗi 2 giây; chỉ cập nhật `Status` hiện tại (`Unreachable` hoặc `Timeout`) và `LastError`.
     - Với luồng `UnLoad` tùy chọn tự suy diễn nhưng file không tồn tại trên đĩa (`missingUnloadedFile == true`), giữ nguyên `Idle` thay vì tính là `Healthy`.
   - Expose `public IReadOnlyList<MachineIoHealthSnapshot> GetMachineIoHealthSnapshots(IReadOnlyList<MachineIoStreamDescriptor>? configuredStreams = null, int slowThresholdMs = 5000)`: đối chiếu với danh sách luồng đang bật trong `MainViewModel.MachineRows` để hiển thị trạng thái `Idle` trước khi poll và ẩn các máy đã tắt/gỡ bỏ.
3. **`IHistoryStore` & `SqliteHistoryStore` ([IHistoryStore.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.Core/Interfaces/IHistoryStore.cs), [SqliteHistoryStore.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.Core/Services/SqliteHistoryStore.cs)):**
   - Thêm default interface property `string? DatabasePath => null;` trên `IHistoryStore`, override `=> _databasePath` trên `SqliteHistoryStore`.
   - Kích thước `.db`, `-wal`, `-shm` đo qua helper đọc `FileInfo.Length` trong `try/catch (IOException or UnauthorizedAccessException)`.
4. **`ErrorLoggerService` ([ErrorLoggerService.cs](file:///c:/Users/s7828/Documents/OTP_Software-main/src/OTPSoftware.App/Services/ErrorLoggerService.cs)):**
   - Thêm `public IReadOnlyList<string> ReadRecentLines(int maxLines = 40)`: mở `LogFilePath` chế độ read-only `FileShare.ReadWrite | FileShare.Delete`, đọc tối đa 32 KB cuối, tách dòng an toàn để hiển thị trong bảng nhật ký.
5. **Thống nhất nguồn lắp ghép (`SystemHealthSnapshotProvider` / `MainViewModel`):**
   - `MainViewModel` cung cấp hàm tạo `SystemHealthSnapshot` không chặn UI: lấy số lượng RAM (`DisplayState.AllUnits.Count`, `DisplayState.EvictedCount`) trên UI hoặc tham số được truyền vào, sau đó đo process memory (`GC.GetTotalMemory(false)` + `Environment.WorkingSet` / `Process.GetCurrentProcess().WorkingSet64`), đọc kích thước DB + tail `gui-error.log` + snapshot `BackgroundMonitor` + `CameraImageService` + `HistoryPersistenceCoordinator` trên worker thread.

### 4.3. Giao diện & Vòng đời `SystemHealthWindow` + `SystemHealthViewModel`
- **Tóm tắt trên 4 thẻ KPI đầu cửa sổ:**
  1. **Memory (RAM):** `WorkingSetMb` + phụ đề `ManagedHeapMb` / `RamUnitsCount` (`Evicted`).
  2. **SQLite 15d Storage:** `TotalStorageBytes` (MB) + phụ đề `.db` / `WAL` / `DB Gen` / `Dropped`.
  3. **Log Watchers & SMB IO:** số luồng `Healthy` / Tổng số luồng trong `MachineStreams` (ví dụ `4 / 4`) + phụ đề `ActiveLogWatchersCount` (số FileSystemWatcher đang chạy) và số luồng lỗi/chậm nếu có.
  4. **Camera / Host Breakers:** số host đang `OPEN` (chặn tạm) vs tổng số host đã probe.
- **Thân cửa sổ:**
  - Grid 1: **Sức khỏe đọc SMB từng máy** (`Machine`, `StreamKind`, `Status`, `LastLatencyMs`, `AvgLatencyMs`, `MaxLatencyMs`, `PollCount`, `TimeoutCount`, `UnreachableCount`, `LastSuccess`, `LastError`).
  - Grid 2: **Circuit Breaker Host Camera/SMB** (`HostName`, `State` Closed/Open, `RemainingCooldown`, `LastSuccessProbe`).
  - Vùng 3: **Nhật ký `gui-error.log` gần đây** (40 dòng mới nhất).
- **Thanh công cụ & hành động:**
  - Nút **Làm mới ngay** (`RefreshCommand`)
  - Nút **Chép chẩn đoán** (`CopyDiagnosticsCommand` -> xuất text tóm tắt toàn bộ snapshot ra clipboard dùng chung cơ chế retry `GridActionsViewModel.SetSafeClipboardAsync`)
  - Nút **Mở thư mục logs** (`OpenLogsFolderCommand` -> chỉ mở thư mục `logs` cục bộ đã qua kiểm tra `SecurityPathValidator` không phải UNC/traversal)
  - Nút **Đóng**
- **Auto-refresh:** `DispatcherTimer` chu kỳ 2 giây chỉ chạy khi `SystemHealthViewModel` đang sống (khởi động khi tạo, dừng ngay khi `Dispose()` trong `Window.Closed`). `MainViewModel.Dispose()` cũng đóng slot nếu còn mở (`_dialogService` / tracking).
- **Đa ngôn ngữ:** Cập nhật đầy đủ khóa trong `Strings.en.xaml`, `Strings.vi.xaml`, `Strings.zh.xaml` và hỗ trợ `LanguageChangedEventManager`.

## 5. Phạm vi còn lại để bên lập kế hoạch/xây dựng quyết định
- Chi tiết bố cục Grid/màu sắc card chuẩn theo Dark Industrial Palette của `App.xaml`.
- Tên file cụ thể và cấu trúc chia test cho `SystemHealthServiceTests` / UI STA tests.
