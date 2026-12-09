# Trạng thái lô và khả dụng trên danh mục SAW

## Điều kiện mở bán hiện tại

Đạt QC chưa đủ để mở bán. Lô cần ở trạng thái IN_STOCK, có kết quả QC phù hợp, loại nông sản và vị trí kho hoạt động, còn hạn sử dụng theo thông tin đã lưu, tồn dùng đơn vị kg và còn khối lượng khả dụng. Quản lý phải nhập báo giá mới theo VND/100 kg và công bố lô theo WEIGHT_V2. Lô có xử lý kiểm đếm, hư hỏng hoặc nghĩa vụ cũ đang khóa sẽ không được bán trong lúc chưa giải quyết.

APPROVED_FOR_STORAGE là đã được duyệt nhập kho; chưa có nghĩa là hàng đã nhập kho hoặc được phép mua. Chỉ khối lượng thực nhập kho, sau khi trừ phần đã giữ, mới có thể khả dụng. Không trừ lượng giữ hàng hai lần.

## Vòng đời bán theo khối lượng

Nhà cung cấp khai báo → tiếp nhận thực tế → QC → duyệt nhập → xác nhận nhập kho → quản lý báo giá và công bố → khách đặt và giữ phần khối lượng → kho duyệt, soạn và xuất phần hàng của đơn.

Khi xuất một phần lô, lô vẫn IN_STOCK nếu còn hàng vật lý. Phần khả dụng còn lại có thể tiếp tục bán nếu thỏa đủ điều kiện. Hết khả dụng do giữ hàng không đồng nghĩa hết hàng vật lý; xuất hết hàng vật lý mới chuyển trạng thái tương ứng. Lịch sử đơn nguyên lô giữ quy tắc cũ theo phiên bản nghiệp vụ.

## Vì sao không còn thấy lô để mua?

- Phần khả dụng đã được đơn khác giữ; đơn PENDING mới cũng giữ hàng.
- Lô đã xuất hết, hết hạn, ngừng công bố hoặc chưa có báo giá theo đơn vị mới.
- Có kiểm đếm, hư hỏng hoặc xử lý chất lượng chưa hoàn tất.
- Loại nông sản, vị trí kho hoặc trạng thái lô không còn đáp ứng điều kiện.

Hủy một đơn giải phóng phần giữ của chính đơn đó, không tự hủy lô hoặc xóa đơn lịch sử. Không suy đoán nguyên nhân cụ thể nếu chưa có dữ liệu từ công cụ hoặc thông báo hệ thống.

## Mã lô và QR

BatchCode là mã nhận diện lô dùng tra cứu và truy xuất. QR được gắn với lô, giữ ổn định khi nhiều khách mua các phần khác nhau. QR không công khai tài khoản hoặc thông tin đơn riêng của khách khác. Khi cần hỏi về một lô, cung cấp đúng BatchCode.

## Phạm vi tra cứu của trợ lý AI
Nhà phân phối chỉ hỏi được về lô đang mở bán (đủ điều kiện mở bán ở trên) hoặc lô chính tài khoản đó đã từng đặt mua, kể cả khi lô sau đó đã giữ hàng, xuất hết hoặc ngừng bán. Lô đã ngừng bán mà tài khoản chưa từng mua thì AI không có quyền xem, và không dùng tài liệu hay lịch sử chat để đoán thông tin lô đó. Lô đã mua vẫn xem được nhưng không mua lại được nếu không còn đủ điều kiện mở bán.
