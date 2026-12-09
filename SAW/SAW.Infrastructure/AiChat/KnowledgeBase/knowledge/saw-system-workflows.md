# Luồng nghiệp vụ và vai trò trong hệ thống SAW (Smart Agri Warehouse)

Tài liệu nội bộ, viết từ mã nguồn SAW, không phải tài liệu bên ngoài. Mục đích: để AI phân tích lô có nguy cơ hao hụt chỉ đề xuất giải pháp mà SAW thật sự có chức năng làm, đúng vai trò, đúng thời điểm. Mỗi đoạn dưới đây tự đủ nghĩa; thuật ngữ vai trò dùng mã chính thức.

## 1. Sáu vai trò (role) trong SAW

[VAI TRÒ SAW] SAW có đúng sáu vai trò, mã chính thức: ADMINISTRATOR, WAREHOUSE_MANAGER, QC_STAFF, OPERATION_STAFF, SUPPLIER, DISTRIBUTOR. Không có vai trò nào tên "OPERATION" hay "kỹ thuật viên kho" hay "bảo vệ". Mỗi vai trò chỉ thấy và làm các chức năng của mình; việc ngoài quyền thì phải nhờ vai trò khác.

[VAI TRÒ ADMINISTRATOR] ADMINISTRATOR (quản trị viên): quản lý tài khoản và quyền truy cập, khóa hoặc mở tài khoản; tạo và sửa loại nông sản (CropType), nhóm hàng (Category), dải nhiệt độ độ ẩm chuẩn và hạn lưu kho khuyến nghị của loại; tạo và công bố bộ tiêu chuẩn kiểm định QC; duyệt hoặc từ chối hợp đồng cung ứng; xem bảng điều khiển quản trị và nhật ký kiểm toán (audit log). Admin cũng có thể từ chối thủ công một lô trong phiếu QC. Admin không soạn hàng, không xuất kho, không duyệt đơn của nhà phân phối.

[VAI TRÒ WAREHOUSE_MANAGER] WAREHOUSE_MANAGER (quản lý kho): theo dõi tồn kho, sức chứa và phân bố chất lượng; đặt giá bán theo VND/100 kg và công bố hoặc dừng bán lô; duyệt hoặc từ chối đơn của nhà phân phối và giữ hàng cho đơn; duyệt hoặc từ chối phiếu kiểm đếm và phiếu loại bỏ lô do nhân viên vận hành lập; gửi đề xuất điều chỉnh khối lượng và giá cho khách khi kiểm đếm phát hiện hao hụt; tạo hợp đồng cung ứng với nhà cung cấp; cấu hình vị trí kho và sức chứa; chạy AI phân tích lô có nguy cơ hao hụt. Quản lý kho KHÔNG nhập nhật ký nhiệt độ độ ẩm (việc của QC_STAFF) và không tự lập phiếu loại bỏ (việc của OPERATION_STAFF).

[VAI TRÒ QC_STAFF] QC_STAFF (nhân viên kiểm định chất lượng): tạo phiếu kiểm định QC cho lô đang chờ kiểm định, nhập kết quả cảm quan, kết quả phòng lab, tiêu chí môi trường, ảnh bằng chứng, hoàn thành phiếu để hệ thống tự phân hạng A đến E; đồng thời là người DUY NHẤT nhập nhật ký nhiệt độ độ ẩm thực tế của lô (nguồn MANUAL, IOT_SENSOR hoặc IMPORT) và xem màn hình theo dõi nhiệt ẩm các lô đang lưu kho. QC_STAFF không soạn hàng, không xuất kho, không duyệt đơn.

[VAI TRÒ OPERATION_STAFF] OPERATION_STAFF (nhân viên vận hành kho): kiểm nhận lô nhà cung cấp gửi tới (xác nhận hoặc từ chối lô, cập nhật số lượng thực nhận); lập phiếu nhập kho và xác nhận nhập kho vào một vị trí kho; soạn hàng theo đơn đã giữ hàng; lập và xác nhận phiếu xuất kho; lập phiếu kiểm đếm tồn kho (COUNT) và phiếu loại bỏ lô (DISPOSAL) kèm tối đa 5 ảnh bằng chứng và lý do. Phiếu do OPERATION_STAFF lập phải được WAREHOUSE_MANAGER duyệt mới có hiệu lực.

[VAI TRÒ SUPPLIER] SUPPLIER (nhà cung cấp): cập nhật hồ sơ, khai báo lô nông sản theo hợp đồng cung ứng còn hiệu lực (loại nông sản, khối lượng, ngày thu hoạch, hạn công bố, dải nhiệt ẩm kỳ vọng, đóng gói), theo dõi trạng thái lô, hủy lô khi còn ở bước đầu, xác nhận hoặc từ chối hợp đồng, yêu cầu hủy hợp đồng. Nhà cung cấp không thấy tồn kho và không can thiệp xử lý hao hụt sau khi lô đã nhập kho.

[VAI TRÒ DISTRIBUTOR] DISTRIBUTOR (nhà phân phối, khách mua): xem danh mục lô đang công bố bán, đặt đơn theo khối lượng, hủy đơn khi còn cho phép, xác nhận đã nhận hàng, từ chối nhận hàng kèm ảnh bằng chứng, phản hồi đề xuất điều chỉnh khối lượng và giá, hỏi trợ lý AI tư vấn mua hàng. Chỉ thấy và thao tác đơn của chính mình. Khách không thấy lô chưa công bố hoặc đã dừng bán, trừ lô chính khách đã từng đặt mua. Trợ lý AI của khách cũng chỉ tra cứu thông tin và báo cáo QC của lô đang mở bán hoặc lô khách đã mua.

## 2. Dữ liệu gốc: loại nông sản, dải bảo quản, hạn

[DỮ LIỆU LOẠI NÔNG SẢN] Mỗi lô thuộc một loại nông sản (CropType) do ADMINISTRATOR quản lý. Loại có dải nhiệt độ (°C), dải độ ẩm (%), hạn lưu kho khuyến nghị (ngày) và nhóm hàng. Dải chuẩn của lô là dải đặt riêng trên lô nếu có, nếu không thì dải của loại. Dải đặt trên lô do nhà cung cấp khai báo khi tạo lô; quản lý kho không sửa được dải của lô đã nhập. Khi dải của lô lệch hẳn dải của loại thì nên nhờ ADMINISTRATOR hoặc nhà cung cấp rà lại dữ liệu, không nên chỉ bảo "đưa nhiệt độ về dải".

[HẠN CÔNG BỐ] Ngày hết hạn (ExpiryDate) của lô là hạn do nhà cung cấp công bố khi khai báo lô, không do SAW tính. Lô đã quá hạn công bố KHÔNG được giữ hàng, soạn hàng hay xuất kho theo đơn và không thể công bố bán; hệ thống báo "Lô hàng đã hết hạn sử dụng". Với lô quá hạn, việc còn làm được là xử lý tồn: kiểm đếm hoặc lập phiếu loại bỏ.

## 3. Hợp đồng cung ứng và khai báo lô

[HỢP ĐỒNG CUNG ỨNG] Trạng thái hợp đồng: PENDING_WAREHOUSE, PENDING_SUPPLIER, PENDING_ADMIN, APPROVED, SUPPLIER_REJECTED, ADMIN_REJECTED, CANCELLATION_REQUESTED, PENDING_ADMIN_CANCELLATION, CANCELLATION_REJECTED, CANCELLED. Luồng: WAREHOUSE_MANAGER soạn hợp đồng và gửi; SUPPLIER xác nhận hoặc từ chối (xác thực email/OTP); ADMINISTRATOR duyệt hoặc từ chối; có nhánh hủy hợp đồng cần admin duyệt. Giá thu mua trong hợp đồng tính VND/kg, là nghiệp vụ riêng, khác giá bán VND/100 kg.

## 4. Vòng đời lô từ khai báo đến nhập kho

[TRẠNG THÁI LÔ] Trạng thái lô (BatchStatus): PENDING_PREDECLARATION và SUBMITTED (chờ kiểm nhận), PENDING_QC (chờ kiểm định), APPROVED_FOR_STORAGE (đạt QC, chờ nhập kho), IN_STOCK (đã nhập kho), RESERVED, PARTIALLY_ISSUED, ISSUED (đã xuất hết), QUARANTINE (tạm giữ chờ xử lý), REJECTED, CANCELLED, DISPOSED (đã loại bỏ). AI phân tích hao hụt chỉ xét lô IN_STOCK còn tồn lớn hơn 0.

[LUỒNG NHẬP LÔ] SUPPLIER khai báo lô (SUBMITTED) → OPERATION_STAFF kiểm nhận, xác nhận khối lượng thực nhận hoặc từ chối (REJECTED, có lý do) → lô chuyển PENDING_QC → QC_STAFF tạo phiếu và nhập kết quả → hoàn thành phiếu: đạt thì APPROVED_FOR_STORAGE (mọi hạng A đến E), không đạt thì REJECTED → OPERATION_STAFF lập phiếu nhập kho, chọn vị trí kho còn sức chứa và xác nhận → lô thành IN_STOCK, tồn kho tăng đúng khối lượng nhập. Sau khi IN_STOCK, SAW không có chức năng kiểm định lại lô.

[QC VÀ HẠNG] Hạng tổng thể của lô là hạng thấp nhất trong các tiêu chí kiểm định (A tốt nhất đến E thấp nhất hợp lệ). Lab FAIL (dư lượng hóa chất hoặc vi sinh) làm lô bị REJECTED. Bộ tiêu chuẩn QC do ADMINISTRATOR tạo theo loại nông sản và được công bố trực tiếp theo phiên bản. QC chỉ xảy ra trước khi nhập kho; kết quả QC đã hoàn thành không sửa được.

## 5. Kho, tồn kho và giám sát nhiệt ẩm

[TỒN KHO VÀ VỊ TRÍ] Tồn kho tính theo kg trong từng vị trí kho (WarehouseLocation, trạng thái ACTIVE, UNDER_MAINTENANCE, INACTIVE). Mỗi vị trí có sức chứa tối đa (kg); nhập kho bị chặn nếu vượt sức chứa. WAREHOUSE_MANAGER và ADMINISTRATOR cấu hình vị trí và sức chứa. SAW KHÔNG có chức năng chuyển lô sang vị trí khác hay sang kho khác, không có chức năng điều khiển điều hòa, quạt hay thiết bị làm lạnh.

[NHẬT KÝ NHIỆT ẨM] Nhật ký môi trường (EnvironmentLog) gồm nhiệt độ, độ ẩm, thời điểm đo, nguồn đo, gắn với lô. Chỉ QC_STAFF ghi nhận; thời điểm đo không được nằm trong tương lai. Hệ thống cảnh báo khi nhiệt độ ngoài dải của lô nhưng vẫn lưu. Hệ thống không tự đo và không tự điều chỉnh nhiệt độ; muốn có dữ liệu mới phải có người đo và nhập. Lô không có nhật ký nghĩa là chưa có dữ liệu, không có nghĩa kho bình thường.

## 6. Bán hàng và đơn của nhà phân phối

[GIÁ BÁN VÀ CÔNG BỐ] Lô IN_STOCK muốn bán phải được WAREHOUSE_MANAGER đặt giá VND/100 kg (chế độ WEIGHT_V2) và công bố. Lô chỉ công bố được khi đủ điều kiện: IN_STOCK, còn hạn, còn khối lượng khả dụng, loại nông sản và vị trí kho hoạt động, không bị khóa vì kiểm đếm hoặc hư hỏng. Không đổi giá hoặc dừng bán lô khi lô đang có đơn chờ duyệt hoặc đã được khách mua; lô đã DISPOSED thì không đổi giá hay công bố.

[LUỒNG ĐƠN HÀNG] Trạng thái đơn: PENDING (chờ duyệt, đã giữ khối lượng), APPROVED, RESERVED (đã giữ hàng), PARTIALLY_PICKED, PICKED (đã soạn đủ), PARTIALLY_ISSUED, ISSUED (đã xuất kho), DELIVERED (khách đã nhận), REJECTED, CANCELLED, DELIVERY_REFUSED, PARTIALLY_REFUSED. DISTRIBUTOR đặt đơn (tối thiểu 100 kg, bước 100 kg, hoặc mua toàn bộ phần khả dụng) → WAREHOUSE_MANAGER duyệt hoặc từ chối (không duyệt được nếu khách đang có công nợ quá hạn hoặc tồn đủ điều kiện không đủ) → giữ hàng → OPERATION_STAFF soạn hàng đã giữ cho chính đơn đó → OPERATION_STAFF lập và xác nhận phiếu xuất kho → DISTRIBUTOR xác nhận đã nhận.

[SOẠN VÀ XUẤT] Chỉ soạn và xuất lô ở trạng thái IN_STOCK, RESERVED hoặc PARTIALLY_ISSUED và còn hạn. Không tự đổi lô của đơn, không chia nhỏ nghĩa vụ đã thống nhất. Xuất một phần thì lô vẫn IN_STOCK nếu còn hàng; xuất hết hàng vật lý thì lô thành ISSUED. Đẩy nhanh xuất một lô nghĩa là duyệt sớm đơn của lô (WAREHOUSE_MANAGER) rồi soạn và xuất (OPERATION_STAFF); không làm được với lô đã quá hạn.

[TỪ CHỐI NHẬN HÀNG VÀ TRẢ HÀNG] Nhà phân phối có thể từ chối nhận lô kèm ảnh bằng chứng; các bên xử lý bên ngoài hệ thống và hàng KHÔNG được nhập lại kho. Luồng trả hàng cũ đã dừng: nông sản tươi không quay lại tồn kho. Thanh toán, hoàn tiền và đối soát nằm ngoài SAW.

## 7. Kiểm đếm, hao hụt và loại bỏ lô

[PHIẾU ĐIỀU CHỈNH TỒN] Phiếu điều chỉnh tồn (StockAdjustment) có hai loại: COUNT (kiểm đếm, khai khối lượng thực đếm của một vị trí) và DISPOSAL (loại bỏ cả lô). Loại điều chỉnh: DAMAGE, SPOILAGE, COUNTING_ERROR, OTHER; với DISPOSAL chỉ được DAMAGE hoặc SPOILAGE. OPERATION_STAFF lập phiếu kèm lý do tối đa 1000 ký tự và tối đa 5 ảnh; WAREHOUSE_MANAGER duyệt (APPROVED) hoặc từ chối (REJECTED). Phiếu chờ duyệt khóa lô khỏi việc bán và xử lý đơn.

[HIỆU LỰC DUYỆT PHIẾU] Duyệt COUNT: tồn của vị trí đổi thành khối lượng thực đếm. Duyệt DISPOSAL: tồn của lô về 0 và lô thành DISPOSED (không thể bán, soạn hay xuất nữa); nếu phiếu gắn với một đơn hàng thì đơn đó bị hủy kèm lý do. Phiếu đã duyệt không sửa lại; muốn đổi phải lập phiếu mới thay thế.

[CHÍNH SÁCH HAO HỤT THEO ĐƠN] Khi kiểm đếm phát hiện thiếu hàng của lô đã có đơn chưa xuất: nếu vẫn đủ hàng cho đơn thì giữ nguyên; thiếu dưới 50 phần trăm khối lượng thỏa thuận thì WAREHOUSE_MANAGER gửi đề xuất khối lượng và thành tiền mới, khách chấp nhận hoặc từ chối; thiếu từ 50 phần trăm hoặc khách từ chối thì hủy toàn đơn chưa xuất và giải phóng hàng. Đây là chính sách của SAW.

## 8. Thông báo, kiểm toán và AI

[THÔNG BÁO VÀ KIỂM TOÁN] Mỗi chuyển trạng thái lô, đơn, hợp đồng, phiếu điều chỉnh sinh thông báo trong ứng dụng cho vai trò liên quan (lô PENDING_QC tới QC_STAFF, lô APPROVED_FOR_STORAGE tới OPERATION_STAFF, lô IN_STOCK tới WAREHOUSE_MANAGER) và một số email cho nhà cung cấp, nhà phân phối. ADMINISTRATOR xem nhật ký kiểm toán các thao tác.

[CHỨC NĂNG AI PHÂN TÍCH HAO HỤT] Chỉ WAREHOUSE_MANAGER và ADMINISTRATOR chạy được. AI xét các lô IN_STOCK còn tồn dựa trên loại nông sản, thời gian bảo quản và hạn công bố, lịch sử nhiệt ẩm và tài liệu RAG. Kết quả chỉ là gợi ý để người dùng quyết định; AI không tự thay đổi tồn kho, giá hay đơn. Mọi giải pháp phải là việc có sẵn trong SAW hoặc việc kiểm tra thực tế tại kho, gán đúng vai trò thực hiện.

## 9. Việc CÓ THỂ làm để giảm hao hụt một lô đang lưu kho

[GIẢI PHÁP KHẢ THI 1] Nhập thêm nhật ký nhiệt độ độ ẩm: QC_STAFF đo thực tế và ghi nhận (chức năng nhật ký môi trường). Phù hợp khi dữ liệu nhiệt ẩm ít, cũ hoặc lệch dải. Quản lý kho không tự nhập được.

[GIẢI PHÁP KHẢ THI 2] Kiểm tra thực tế khu vực lưu kho (thông gió, thiết bị làm lạnh, độ kín, đọng nước): người đi kiểm tra là WAREHOUSE_MANAGER hoặc OPERATION_STAFF. SAW không điều khiển thiết bị, nên việc này là kiểm tra và xử lý ngoài hệ thống rồi ghi nhận bằng nhật ký nhiệt ẩm do QC_STAFF nhập.

[GIẢI PHÁP KHẢ THI 3] Đẩy nhanh tiêu thụ lô còn hạn: WAREHOUSE_MANAGER xem lại giá bán VND/100 kg và công bố bán lô, duyệt sớm đơn đang chờ của lô; OPERATION_STAFF ưu tiên soạn và xuất phiếu cho đơn đã giữ hàng. Chỉ áp dụng cho lô còn hạn, không bị khóa vì phiếu điều chỉnh, không có đơn chờ làm khóa giá.

[GIẢI PHÁP KHẢ THI 4] Xử lý tồn thực tế: OPERATION_STAFF lập phiếu kiểm đếm (COUNT) khi nghi hao hụt khối lượng, hoặc phiếu loại bỏ lô (DISPOSAL, loại DAMAGE hoặc SPOILAGE, kèm ảnh) khi lô đã hư hỏng, đã quá hạn hoặc không còn bán được; WAREHOUSE_MANAGER duyệt phiếu. Đây là cách duy nhất làm tồn kho SAW phản ánh đúng hư hỏng thật.

[GIẢI PHÁP KHẢ THI 5] Rà soát dữ liệu chuẩn: ADMINISTRATOR kiểm tra dải nhiệt ẩm và hạn lưu kho khuyến nghị của loại nông sản trong danh mục loại nông sản khi dải chuẩn có vẻ sai; dải đặt riêng trên lô do nhà cung cấp khai báo nên cần liên hệ nhà cung cấp.

## 10. Việc SAW KHÔNG có, không đề xuất

[KHÔNG CÓ TRONG SAW] SAW không có: chuyển lô sang vị trí hoặc kho khác; kiểm định lại hay sửa kết quả QC của lô đã nhập kho; loại lô khỏi danh mục bằng cách khác ngoài phiếu loại bỏ; điều khiển nhiệt độ, độ ẩm, thiết bị kho; cảm biến tự đồng bộ; khuyến mãi hay giảm giá theo chiến dịch (chỉ có đặt giá bán VND/100 kg cho lô); thanh toán, hoàn tiền; trả hàng về kho; sửa dải nhiệt ẩm của lô sau khi lô đã khai báo; gán việc cho vai trò không có quyền (ví dụ để quản lý kho nhập nhật ký nhiệt ẩm hay lập phiếu loại bỏ). Không đề xuất các việc này.
