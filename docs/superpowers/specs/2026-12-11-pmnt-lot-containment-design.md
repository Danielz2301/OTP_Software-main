# Thiết kế ngắn: Truy vết & Khoanh vùng Lô PMNT (Phương án B)

## Mục tiêu & Phạm vi
Cho phép kỹ sư/vận hành nhập danh sách nhiều jig `PMNT` nghi lỗi ngay trên thanh lọc chính để khoanh vùng toàn bộ tấm (`PanelName`) đã từng chạy qua các jig đó (cả `OK` và `NG` theo bộ lọc hiện tại), rồi sao chép danh sách `PanelName` duy nhất hoặc xuất CSV cách ly để kiểm tra lại.

## Quyết định thiết kế
- **Cách chọn:** Phương án B (mở rộng thanh lọc `SearchPmnt` + công cụ xuất danh sách tấm duy nhất trên lưới chính); không mở thêm cửa sổ riêng hay thêm query SQLite mới để giữ diff tối thiểu, chỉ tác động trên tập dữ liệu đã nạp trong RAM.
- **Khớp nhiều PMNT (cùng một hàm dùng chung cho cả UI & background):**
  - Thêm `UnitFilterService.ParsePmntTokens` & `UnitFilterService.MatchesPmntPattern` tách token theo `,`, `;`, khoảng trắng và xuống dòng; khớp **OR** không phân biệt hoa-thường theo từng token (`Contains`). Giữ nguyên tối ưu không cấp phát khi chỉ có 0–1 token.
  - Gọi thống nhất hàm này tại `UnitFilterService.IsUnitInScope`, `GuiDisplayState.PopulateScopeAndCounters` và `GuiDisplayState.TryApplyIncremental` (giữ nguyên chữ ký `UnitFilterSpec.PmntPattern`).
  - Mở rộng nhẹ ô `txtSearchPMNT` (`Width: 148`), cập nhật tooltip ở `Strings.{en,vi,zh}.xaml`, và thêm mục menu chuột phải *Thêm PMNT này vào bộ lọc* (`AddPmntToFilterCommand`).
- **Khoanh vùng & Xuất cách ly trên thanh công cụ DataGrid:**
  - Tách helper tổng hợp danh sách tấm duy nhất (`BuildContainmentPanels` trong `Core`, giữ thứ tự, khử trùng `PanelName` case-insensitive, gom các lần chạy lặp `RunCount`, danh sách `PMNT`, máy, `FirstSeen`/`LastSeen`, `OK/NG`, `Errors`, `AoiResult`/`AoiDefectCode`).
  - Nút **Copy Panels** (`CopyFilteredPanelsCommand`): sao chép toàn bộ `PanelName` duy nhất của `DisplayState.ShownUnits` (1 dòng/mã) qua `WriteClipboardAsync`.
  - Nút **Lot CSV** (`ExportContainmentCsvCommand`): lưu file CSV UTF-8 BOM (chống formula injection qua `IExportService.ConvertToSafeCsvText`, ghi nguyên tử qua `.tmp` + `FileIoRetryHelper`).

## Không nằm trong phạm vi
- Không truy vấn ngược SQLite 15 ngày cho các tấm đã bị `MaxRetainedUnits` hoặc bộ lọc cửa sổ ngày cắt khỏi RAM.
- Không đánh giá tự động "đã test lại OK trên jig tốt khác".
