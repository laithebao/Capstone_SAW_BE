# Kiểm Định Chất Lượng Lô Hàng — Nhà Phân Phối Cần Biết Gì?

## Chatbot trả lời về những lô nào?
Trợ lý AI chỉ tra cứu thông tin và báo cáo kiểm định của hai nhóm lô: (1) lô đang mở bán trong danh mục; (2) lô chính nhà phân phối này đã từng đặt mua. Lô không còn bán và chưa từng được tài khoản này mua thì AI không cung cấp thông tin. Lô của nhà phân phối khác, lô chưa công bố bán, lô đã bị loại hoặc dừng bán sẽ không tra cứu được.

## Lô được kiểm định như thế nào trước khi bán?
Trước khi nhập kho, QC Staff tạo phiếu kiểm định cho lô và nhập các phần sau:
- **Kết quả cảm quan**: độ tươi, độ đồng đều kích cỡ, màu sắc, độ chín, tỷ lệ hư hỏng bề mặt.
- **Kết quả phòng lab**: dư lượng hóa chất và vi sinh, mỗi chỉ tiêu có thể là PASS, FAIL hoặc NOT_TESTED.
- **Tiêu chí kiểm định** theo bộ tiêu chuẩn của loại nông sản: kiểu số, văn bản hoặc đúng/sai.

Khi QC Staff hoàn thành phiếu, hệ thống tự đánh giá từng tiêu chí và quyết định kết quả PASS hoặc FAIL cùng hạng A–E. Phiếu đã hoàn thành bị khóa, không sửa hay đánh giá lại.

## Khi nào lô bị loại?
- Hệ thống tự động: lô bị REJECTED (FAIL, không có hạng) khi có một tiêu chí **nghiêm trọng** (critical) không đạt. Tiêu chí đúng/sai không đạt mà được đánh dấu nghiêm trọng cũng làm lô FAIL ngay.
- Thủ công: quản trị viên (ADMINISTRATOR) có thể từ chối một lô còn ở PENDING_QC, QUARANTINE hoặc APPROVED_FOR_STORAGE, kèm lý do.
- Ngoài ra nhân viên kiểm nhận có thể từ chối lô ngay từ bước tiếp nhận.

Lô bị REJECTED không được nhập kho và không bao giờ xuất hiện trong danh mục bán. Kết quả lab FAIL được ghi lại trong phiếu; nó làm lô bị loại khi bộ tiêu chuẩn có tiêu chí nghiêm trọng tương ứng không đạt. Không khẳng định mọi kết quả lab FAIL đều tự động loại lô nếu báo cáo không nêu rõ.

## Ý nghĩa các trường trong báo cáo QC mà AI đọc được

| Trường | Giá trị | Ý nghĩa |
|---|---|---|
| qcResult | PASS | Phiếu đạt, lô được duyệt nhập kho |
| qcResult | FAIL | Phiếu không đạt, lô bị loại |
| qualityGrade | A–E | Hạng tổng thể của lô |
| chemicalResidueStatus | PASS / FAIL / NOT_TESTED | Kết quả lab dư lượng hóa chất; NOT_TESTED là không kiểm chỉ tiêu này |
| pathogenStatus | PASS / FAIL / NOT_TESTED | Kết quả lab vi sinh; nếu FAIL có ghi tên vi sinh vật |
| criterionDetails | evaluatedGrade, isPassed | Hạng và đạt hay không của từng tiêu chí |

AI chỉ đọc phiếu kiểm định đã hoàn thành gần nhất của lô; phiếu nháp hoặc đang làm dở không hiển thị. Báo cáo không hiển thị giá trị đúng/sai gốc của tiêu chí kiểu đúng/sai, chỉ có kết luận đạt hay không.

## Tiêu chí nào quyết định hạng lô?
Hạng tổng thể là hạng thấp nhất trong các tiêu chí kiểu số và văn bản có hạng. Tiêu chí đúng/sai không có hạng, chỉ quyết định đạt hay không đạt. Nếu lô không có tiêu chí nào được xếp hạng và không có tiêu chí nghiêm trọng nào trượt thì hạng là A. Hệ thống không trả sẵn một trường "tiêu chí quyết định hạng"; AI chỉ có thể chỉ ra các tiêu chí có evaluatedGrade thấp nhất trong criterionDetails.

## Tôi có thể tin tưởng hạng chất lượng không?
Bộ tiêu chuẩn kiểm định do quản trị viên tạo theo loại nông sản và được công bố theo phiên bản. Mỗi phiếu ghi tên bộ tiêu chuẩn và số phiên bản đã dùng, nên có thể biết hạng được chấm theo chuẩn nào. Không có cơ chế yêu cầu nhiều quản lý cùng duyệt một bộ tiêu chuẩn; không nói như vậy với người dùng.
