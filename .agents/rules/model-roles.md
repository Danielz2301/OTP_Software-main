# Phân vai trò Model với Superpowers

Khi làm việc trong dự án này bằng Superpowers (đặc biệt khi dùng `/teamwork` hoặc `/swarm`), áp dụng phân vai model như sau:

## 1. Thiết kế / Lập kế hoạch / Review
- **Skills**: `brainstorming`, `writing-plans`, `requesting-code-review`
- **Model ưu tiên**: `Gemini 4 Neon Extra High`
- **Nhiệm vụ**: Phân tích kiến trúc, chốt thiết kế, chia nhỏ kế hoạch triển khai và review chéo kết quả trước khi hoàn tất.

## 2. Thực thi / Sửa lỗi
- **Skills**: `executing-plans`, `test-driven-development`, `systematic-debugging`
- **Model ưu tiên**: `Gemini 4 Hydrogen Extra High`
- **Nhiệm vụ**: Triển khai code theo kế hoạch đã chốt, viết và chạy test theo TDD, xử lý các lỗi thông thường.
- **Leo thang khi gặp bug khó**: Nếu `systematic-debugging` xử lý lỗi phức tạp (liên quan nhiều file/đồng bộ) hoặc lặp 2–3 vòng chưa dứt điểm, chuyển bước phân tích nguyên nhân sang `Gemini 4 Neon Extra High`.

## 3. Lưu ý áp dụng
- Trong chế độ `/teamwork` hoặc `/swarm`: Coordinator gắn đúng model theo vai trò cho từng worker.
- Trong phiên làm việc đơn lẻ (không dùng `/teamwork` hoặc `/swarm`): Chuyển model thủ công tại **Model Selection** theo đúng bảng phân vai trên.
