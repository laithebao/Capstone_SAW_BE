# Đặt hàng và theo dõi đơn hàng SAW

## Đơn mua mới theo khối lượng — WEIGHT_V2

1. Chọn lô trong danh mục và khối lượng muốn mua. Giá bán được niêm yết bằng VND/100 kg; giá thu mua của hợp đồng nhà cung cấp là VND/kg và là nghiệp vụ riêng.
2. Khối lượng tối thiểu thông thường là 100 kg, tăng theo bước 100 kg. Có thể chọn MAX để mua toàn bộ phần còn khả dụng của lô, kể cả phần lẻ hoặc dưới 100 kg. Khối lượng tối đa có ba chữ số thập phân.
3. Kiểm tra giỏ hàng, đơn giá, khối lượng và thành tiền. Khi tồn kho hoặc giá thay đổi, phải kiểm tra và xác nhận lại trước khi gửi.
4. Điền địa chỉ nhận, số điện thoại, ngày nhận mong muốn và ghi chú. Đọc và xác nhận chính sách xử lý hao hụt của đơn.
5. Gửi đơn chờ duyệt. Hệ thống kiểm tra giá và tồn kho, đồng thời giữ khối lượng cho đơn PENDING. Nhiều người không thể cùng giữ một phần tồn đã hết. Kho chưa được soạn hoặc xuất đơn chưa duyệt.
6. Quản lý kho duyệt, nhân viên soạn phần hàng đã giữ cho chính đơn đó và lập phiếu xuất. Đơn WEIGHT_V2 có nhiều dòng được xuất cùng nhau trong một lần; không tự ý thay lô hoặc chia nhỏ nghĩa vụ đã thống nhất.
7. Nhà phân phối theo dõi đơn và xác nhận nhận hàng hoặc gửi từ chối giao nhận kèm bằng chứng theo quyền và trạng thái của đơn.

Thành tiền dòng = khối lượng kg × đơn giá VND/100 kg ÷ 100, làm tròn đến hai chữ số thập phân. Hệ thống lưu đơn giá đã thỏa thuận cho từng dòng. Thay giá mở bán sau đó không tự đổi giá đơn đã đặt. Thanh toán, hoàn tiền và đối soát thực hiện bên ngoài hệ thống; trạng thái giao nhận không chứng minh đã thanh toán.

## Khi kiểm đếm phát hiện hao hụt

Chỉ kiểm đếm được quản lý phê duyệt mới cập nhật tồn và áp dụng xử lý đơn. Phần hàng chưa được đặt bù hao hụt trước, sau đó phân bổ trong cùng lô theo thứ tự đặt hàng và giữ các vị trí đã phân bổ khi còn đáp ứng được.

- Nếu đơn vẫn đủ hàng: giữ nguyên nghĩa vụ, không yêu cầu khách chấp nhận giảm lượng.
- Nếu thiếu dưới 50% so với khối lượng thỏa thuận ban đầu của dòng: khách nhận đề xuất khối lượng thực tế và thành tiền mới do quản lý kho nhập và gửi xác nhận. Đơn tạm dừng xử lý để khách chấp nhận hoặc từ chối; kho không tự xác nhận thay khách.
- Nếu thiếu từ 50%: theo chính sách đã xác nhận lúc đặt, hủy toàn đơn WEIGHT_V2 chưa xuất, gửi lý do và lời xin lỗi, giải phóng phần hàng của chính đơn đó. Đây là chính sách SAW, không phải quy định pháp luật hoặc FAO.
- Khách từ chối đề xuất cũng hủy toàn đơn chưa xuất. Hàng tốt còn lại không bị tự tiêu hủy; hàng của đơn khác và phần đã xuất không bị giải phóng hoặc hủy theo đơn này.

Tỷ lệ hao hụt luôn so với khối lượng ban đầu, kể cả sau nhiều lần kiểm đếm. Màn hình chi tiết giữ lịch sử đề xuất và phản hồi. Hủy đơn không tự thực hiện hoàn tiền.

## Lịch sử đơn nguyên lô

Đơn LEGACY_WHOLE_LOT vẫn hiển thị khối lượng và giá nguyên lô đã chốt, không được đổi nhãn thành giá/100 kg. Giá cũ chưa rõ đơn vị không được tự chuyển đổi để mở bán; quản lý phải nhập báo giá mới theo VND/100 kg.

## Truy xuất và quyền riêng tư

QR thuộc lô và tiếp tục dùng khi lô được bán một phần. QR không chứng minh quyền sở hữu, chữ ký số hay thanh toán. Chỉ giải thích thông tin truy xuất mà hệ thống thực sự công bố; không hứa cung cấp toàn bộ hồ sơ QC hoặc thông tin đơn hàng của khách khác. Nhà phân phối chỉ xem và thao tác các đơn thuộc tài khoản của mình.
