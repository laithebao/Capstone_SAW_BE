# Đọc Hiểu Báo Cáo Kiểm Định Chất Lượng — Dành cho Nhà Phân Phối

## Báo cáo QC gồm những gì?
Với lô đang mở bán hoặc lô mình đã mua, nhà phân phối có thể hỏi AI về báo cáo kiểm định hoàn thành gần nhất của lô, gồm kết quả cảm quan, kết quả phòng lab, từng tiêu chí của bộ tiêu chuẩn và bộ tiêu chuẩn đã dùng. Lô không mở bán và chưa từng mua thì AI không cung cấp.

## Kết quả cảm quan — QC Staff đánh giá tại kho

| Chỉ số | Ý nghĩa thực tế |
|---|---|
| Độ tươi (FreshnessScore) | Hàng tươi đến mức nào khi nhập kho |
| Độ đồng đều kích cỡ (SizeScore) | Hàng có đều kích cỡ không — quan trọng với bán lẻ |
| Màu sắc (ColorScore) | Màu sắc đặc trưng của loại nông sản |
| Độ chín (RipenessScore) | Mức độ chín — ảnh hưởng đến thời gian sử dụng còn lại |
| Tỷ lệ hư hỏng (DamagePercentage) | Phần trăm hàng bị dập, nám, hư — **con số này càng thấp càng tốt** |

**Tỷ lệ hư hỏng cao** (DamagePercentage lớn) là dấu hiệu cần chú ý — đặc biệt nếu lô chỉ đạt hạng C, D, E do chỉ tiêu này.

## Kết quả phòng lab — An toàn thực phẩm

| Kết quả | Ý nghĩa cho nhà phân phối |
|---|---|
| **Dư lượng hóa chất: PASS** | Kết quả lab dư lượng ở mức đạt |
| **Dư lượng hóa chất: FAIL** | Không đạt, có ghi giá trị dư lượng và đơn vị; lô thường bị loại khi tiêu chí nghiêm trọng tương ứng không đạt |
| **Vi sinh: PASS** | Không phát hiện vi sinh gây hại |
| **Vi sinh: FAIL** | Có ghi tên vi sinh vật; lô thường bị loại khi tiêu chí nghiêm trọng tương ứng không đạt |
| **NOT_TESTED** | Chỉ tiêu này không được kiểm cho lô này |

Báo cáo còn có tên phòng lab và thời điểm xét nghiệm nếu đã ghi nhận. Lô bị loại không được bán nên nhà phân phối không gặp lô REJECTED trong danh mục.

## Tiêu chí nào kéo hạng xuống?
Hạng tổng thể là hạng thấp nhất trong các tiêu chí kiểu số và văn bản. AI xem criterionDetails (evaluatedGrade, isPassed) để chỉ ra tiêu chí có hạng thấp nhất; hệ thống không có trường riêng gọi là "tiêu chí quyết định hạng". Có thể hỏi: *"Tiêu chí nào khiến lô này chỉ đạt hạng C?"*

## Câu hỏi thực tế nhà phân phối hay hỏi
- "Lô [BatchCode] đạt hạng mấy và vì sao?"
- "Tỷ lệ hư hỏng của lô này là bao nhiêu?"
- "Kết quả kiểm tra dư lượng hóa chất của lô này như thế nào?"
- "Lô này còn hạn sử dụng bao lâu?"
- "Điều kiện bảo quản tốt nhất cho lô [loại nông sản] này là gì?"
