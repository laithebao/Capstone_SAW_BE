using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SAW.Application.Exceptions;
using SAW.Application.Features.SupplyContracts;
using SAW.Domain.Entities;

namespace SAW.Infrastructure.Contracts;

internal static class PreharvestDocument
{
    internal static void ValidateParties(IConfiguration? config, Supplier supplier, Account buyerAccount)
    {
        foreach (var key in new[] { "Name", "TaxCode", "Address", "Contact" })
            if (string.IsNullOrWhiteSpace(config?[$"SupplyContracts:Buyer:{key}"]))
                throw new ConflictException("Chưa cấu hình đầy đủ thông tin pháp lý thực tế của bên thu mua. Liên hệ quản trị trước khi giao kết.");
        if (!bool.TryParse(config?["SupplyContracts:Buyer:InformationConfirmed"], out var confirmed) || !confirmed)
            throw new ConflictException("Đơn vị vận hành cần xác nhận thông tin bên thu mua đã được rà soát; không dùng dữ liệu mặc định làm thông tin pháp lý.");
        if (new[] { supplier.SupplierName, supplier.TaxCode, supplier.Address, supplier.LegalRepresentative, supplier.Email }.Any(string.IsNullOrWhiteSpace))
            throw new ConflictException("Hồ sơ nhà cung cấp còn thiếu tên, định danh, địa chỉ, đại diện pháp lý hoặc email giao dịch.");
        if (string.IsNullOrWhiteSpace(buyerAccount.Email))
            throw new ConflictException("Tài khoản quản lý kho tạo hợp đồng chưa có email giao dịch.");
    }

    internal static SupplyContractRevision Build(SupplyContract c, Supplier? supplier, CropType? crop, IConfiguration? config, Account? buyerAccount)
    {
        string Buyer(string name) => config?[$"SupplyContracts:Buyer:{name}"]?.Trim() is { Length: > 0 } value ? value : "[Chưa cấu hình thông tin thực tế]";
        string Text(string? text) => string.IsNullOrWhiteSpace(text) ? "[Cần bổ sung trước khi giao kết]" : text.Trim();
        string Clause(string? text, string standard) => string.IsNullOrWhiteSpace(text) ? standard : text.Trim();
        string Date(DateOnly? date) => date?.ToString("dd/MM/yyyy") ?? "theo lịch khai báo lô trong thời hạn hợp đồng";
        string Money(decimal value) => value.ToString("N2", CultureInfo.GetCultureInfo("vi-VN"));
        string Kg(decimal value) => value.ToString("#,##0.###", CultureInfo.GetCultureInfo("vi-VN"));
        decimal total;
        try { total = checked(c.DeliveryQuantityKg * c.UnitPriceVndPerKg); }
        catch (OverflowException) { throw new BadRequestException("Sản lượng nhân đơn giá vượt giới hạn giá trị hợp đồng."); }
        if (total > 9999999999999999.99m) throw new BadRequestException("Giá trị hợp đồng vượt giới hạn lưu trữ.");
        var p = c.ProcurementTermsJson is { } json ? JsonSerializer.Deserialize<ProcurementTerms>(json) : null;
        var now = DateTime.UtcNow;
        var content = $"""
            CỘNG HÒA XÃ HỘI CHỦ NGHĨA VIỆT NAM
            Độc lập - Tự do - Hạnh phúc

            HỢP ĐỒNG THU MUA NÔNG SẢN TRƯỚC THU HOẠCH
            Số: {c.ContractCode} · Phiên bản: {c.Revision}
            Ngày lập phiên bản: {now.AddHours(7):dd/MM/yyyy HH:mm:ss} (giờ Việt Nam)
            Các bên tự nguyện thỏa thuận trên cơ sở Bộ luật Dân sự 91/2015/QH13; Luật Thương mại 36/2005/QH11 khi thuộc phạm vi áp dụng; Luật Giao dịch điện tử 20/2023/QH15 và các sửa đổi đã có hiệu lực; pháp luật về an toàn thực phẩm và bảo vệ dữ liệu cá nhân có liên quan.

            BÊN A – BÊN THU MUA: {Buyer("Name")}
            Mã số thuế/định danh: {Buyer("TaxCode")}
            Địa chỉ: {Buyer("Address")}
            Người đại diện thực hiện hợp đồng: {Text(buyerAccount?.FullName)}
            Chức danh: Quản lý kho
            Email giao dịch của quản lý kho: {Text(buyerAccount?.Email)} · Liên hệ: {Buyer("Contact")}

            BÊN B – BÊN CUNG CẤP: {Text(supplier?.SupplierName)}
            Mã số thuế/định danh: {Text(supplier?.TaxCode)}
            Địa chỉ: {Text(supplier?.Address)}
            Đại diện pháp lý: {Text(supplier?.LegalRepresentative)}
            Người liên hệ: {Text(supplier?.ContactPerson)}
            Email giao dịch: {Text(supplier?.Email)} · Điện thoại: {Text(supplier?.PhoneNumber)}

            Điều 1. Đối tượng và nguồn gốc
            Nông sản: {Text(crop?.CropName)} · Mã: {Text(crop?.CropCode)}.
            Tổng cam kết toàn hợp đồng: {Kg(c.DeliveryQuantityKg)} kg cho một đợt thu mua trước thu hoạch. Thời hạn dài không tạo nghĩa vụ giao hàng theo tuần/tháng.
            Vùng trồng và nguồn gốc được khai báo, đối chiếu trong hồ sơ lô; {(p?.GrowingAreaId is null ? "hai bên chưa ràng buộc một vùng trồng cụ thể trong điều khoản này" : "vùng trồng phải khớp lựa chọn đã ghi trong dữ liệu phiên bản")}.
            Một lô hàng có thể gồm nhiều bao/thùng/kiện; mỗi bao/thùng không phải một Product Batch mới.

            Điều 2. Giá và thanh toán
            Đơn giá thu mua: {Money(c.UnitPriceVndPerKg)} VNĐ/kg. Giá trị dự kiến theo sản lượng cam kết: {Money(total)} VNĐ; giá trị hàng thực tế căn cứ lượng được nghiệm thu, không tự coi hàng khai báo là hàng đã mua.
            Phương thức: {Clause(p?.PaymentMethod, "Chuyển khoản hoặc tiền mặt theo thỏa thuận giữa hai bên")}. Thời hạn: {Clause(p?.PaymentDeadline, "Hai bên thống nhất khi nghiệm thu, căn cứ khối lượng thực tế được chấp nhận")}.
            Các khoản thuế, chứng từ và chi phí được xử lý theo thỏa thuận hợp pháp và quy định áp dụng. SAW không thanh toán trực tuyến, không tự xác nhận đã thanh toán.

            Điều 3. Hiệu lực và lịch thực hiện
            Ngày hiệu lực dự kiến: {c.StartDate:dd/MM/yyyy}. Hạn cuối thực hiện: {c.EndDate:dd/MM/yyyy}.
            Thu hoạch dự kiến: {Date(p?.ExpectedHarvestDate)}. Giao nhận dự kiến: {Date(p?.ExpectedDeliveryDate)}.
            Việc giao kết cần đủ xác nhận của hai bên trên cùng phiên bản và phê duyệt nội bộ; ngày hiệu lực không thay thế điều kiện có hiệu lực theo pháp luật. Không phát sinh nghĩa vụ giao nhận trước khi hoàn tất các bước này.
            Đổi ngày hoặc điều khoản ngoài cơ chế đã thống nhất cần phiên bản/thỏa thuận mới được hai bên xác nhận, không sửa ngược nội dung đã xác nhận.

            Điều 4. Giao nhận, bao bì và vận chuyển
            Địa điểm: {Clause(p?.DeliveryLocation, Buyer("Address"))}. Bao bì: {Clause(p?.PackagingRequirements, "Bảo đảm phù hợp với nông sản, giữ chất lượng và an toàn trong quá trình vận chuyển, lưu kho")}.
            Trách nhiệm vận chuyển và chi phí: {Clause(p?.TransportResponsibilities, "Bên B phối hợp giao hàng đến kho; hai bên thống nhất lịch giao, phương tiện và chi phí trước khi giao nhận")}.
            Bên B thông báo lịch và cung cấp hồ sơ nguồn gốc; Bên A tổ chức tiếp nhận, cân thực tế và ghi nhận sai lệch. Không suy diễn số bao ban đầu thành tồn kho bao còn lại.

            Điều 5. Chất lượng, kiểm nhận và nghiệm thu
            Yêu cầu: {Clause(p?.QualityRequirements, "Nông sản có nguồn gốc rõ ràng, đáp ứng bộ tiêu chuẩn kiểm định áp dụng tại SAW và kết quả nghiệm thu thực tế")}.
            Kiểm nhận thực tế, QC theo bộ tiêu chuẩn áp dụng và xác nhận nhập kho là các bước riêng. Chỉ lượng đạt điều kiện và nhập kho thành công được ghi nhận hoàn thành nghĩa vụ hàng hóa; không đồng nghĩa hoàn thành thanh toán.
            Bên A có thể từ chối hàng không phù hợp theo căn cứ hợp đồng/pháp luật, phải thông báo và ghi rõ lý do, số lượng bị ảnh hưởng. Hai bên thống nhất xử lý; không xóa lịch sử hoặc hủy ngược hàng đã nghiệm thu chỉ vì một báo cáo mùa vụ.

            Điều 6. Dung sai và thiếu hụt
            Dung sai thiếu sản lượng thỏa thuận: {p?.QuantityTolerancePercent}%. Sản lượng đạt từ {100m - (p?.QuantityTolerancePercent ?? 10m)}% cam kết nằm trong dung sai và có thể gửi lô để kiểm nhận; dưới mức này Bên B phải gửi bằng chứng thiếu sản lượng tại hồ sơ hợp đồng trước khi gửi lô.
            Trong dung sai: lượng thực tế đạt chất lượng và nghiệm thu có thể hoàn thành nghĩa vụ số lượng. Ngoài dung sai: Bên B báo cáo nguyên nhân và bằng chứng; yêu cầu miễn phần thiếu được xem xét riêng với quyết định tiếp nhận hàng còn lại.
            Không chấp thuận bằng chứng không tự động làm hủy hợp đồng hoặc từ chối hàng phù hợp. Không được miễn vượt lượng đã phê duyệt. Nếu lượng cân/QC thấp hơn quyết định tiếp nhận trước đó, phải đánh giá lại.
            {(p?.SevereShortfallThresholdPercent > 0 ? $"Theo điều khoản riêng đã lưu: dưới {p.SevereShortfallThresholdPercent}% cam kết cần quyết định tiếp nhận cho đúng lượng thực tế." : "")} Mất trắng không tạo lô 0 kg; hai bên trao đổi khắc phục hoặc chấm dứt theo quy trình.

            Điều 7. Sản lượng vượt cam kết
            Bên A không bắt buộc nhận phần dư. Số lượng và giá mua thêm cần thỏa thuận hợp lệ được hai bên xác nhận trước khi tiếp nhận; không tự tăng sản lượng cam kết.

            Điều 8. Thông báo và xem xét sự cố
            Bên B thông báo sớm sự cố thời tiết, sâu bệnh, năng suất, chậm thu hoạch hoặc vận chuyển, mô tả ảnh hưởng và gửi bằng chứng liên quan. Không áp dụng ngưỡng sản lượng máy móc cho sự cố chỉ chậm lịch.
            Bên A xem xét bằng chứng và điều khoản, ghi lý do khi từ chối hoặc yêu cầu bổ sung. Bên B được bổ sung, gửi lại hoặc không tiếp tục yêu cầu. Hồ sơ mỗi lần được bảo toàn; yêu cầu đang chờ không tự thay đổi trạng thái hiệu lực của hợp đồng.
            Quyết định trong phạm vi điều khoản này được lưu riêng, không sửa nội dung phiên bản đã xác nhận. Gia hạn, mua thêm hoặc thay đổi điều khoản ngoài phạm vi cần thỏa thuận mới.

            Điều 9. Phân bổ rủi ro và bất khả kháng
            Không coi mọi mất mùa là bất khả kháng. Bên viện dẫn phải cung cấp căn cứ, thông báo và phối hợp hạn chế thiệt hại; việc miễn trách nhiệm, kéo dài thời hạn hoặc từ chối thực hiện được xem xét theo điều kiện thực tế và pháp luật áp dụng.
            SAW không tự đặt phạt tiền hoặc giảm đơn giá vì thiếu sản lượng. Điều này không loại trừ trách nhiệm bồi thường hợp pháp khi có đủ căn cứ; không cho phép ép giá hay từ chối nhận hàng trái thỏa thuận.

            Điều 10. Thay đổi và chấm dứt
            Hai bên ưu tiên khắc phục, thương lượng. Chấm dứt/hủy bỏ cần căn cứ, sự chấp thuận hoặc quyền hợp pháp và thông báo theo quy định; báo cáo bị từ chối hoặc đến hạn không tự xóa hợp đồng.
            Nghĩa vụ thanh toán, chứng từ, bảo mật, giải quyết tranh chấp và nghĩa vụ đã phát sinh được xử lý theo thỏa thuận và pháp luật; hồ sơ giao nhận đã thực hiện được bảo toàn.

            Điều 11. Xác nhận điện tử và hồ sơ
            Mỗi bên đọc đầy đủ, xác nhận có thẩm quyền và dùng mã Email OTP gửi đến email đã xác thực của tài khoản thực hiện. Cả hai xác nhận cùng phiên bản/mã kiểm tra nội dung. Quản trị viên chỉ phê duyệt nội bộ, không thay mặt hai bên giao kết.
            Email OTP là phương thức ghi nhận chấp thuận bằng phương tiện điện tử; SHA-256 kiểm tra toàn vẹn. Không phải chữ ký số, chứng thư số hoặc chữ ký điện tử chuyên dùng bảo đảm an toàn đã được chứng nhận. Không bảo đảm tuyệt đối chống tranh chấp.
            Nội dung, lịch sử xác nhận và bằng chứng được lưu với quyền truy cập theo vai trò/hợp đồng; không công khai dữ liệu cá nhân hoặc bằng chứng. Các bên được truy xuất hồ sơ, phản ánh sai lệch qua đơn vị vận hành.

            Điều 12. Tranh chấp và điều khoản bổ sung
            Ưu tiên trao đổi, thương lượng và hòa giải; nếu không giải quyết được, sử dụng cơ quan/tổ chức giải quyết tranh chấp có thẩm quyền theo thỏa thuận hợp pháp và pháp luật áp dụng.
            {c.Terms ?? "Không có điều khoản bổ sung."}
            Mẫu nghiệp vụ prototype cần được các bên và người có chuyên môn pháp lý rà soát trước khi dùng trong giao dịch thương mại thật.

            XÁC NHẬN VÀ PHÊ DUYỆT
            Đại diện Bên A: trạng thái và thời điểm xác nhận Email OTP được lưu trong hồ sơ xác nhận riêng của phiên bản.
            Đại diện Bên B: trạng thái và thời điểm xác nhận Email OTP được lưu trong hồ sơ xác nhận riêng của phiên bản.
            Administrator: kết quả và thời điểm phê duyệt nội bộ được lưu riêng. Các bằng chứng này không thay đổi nội dung được hai bên xác nhận.
            """;
        return new SupplyContractRevision { Contract = c, SupplyContractId = c.SupplyContractId, Revision = c.Revision,
            TemplateVersion = "SAW-PREHARVEST-3", SentAt = now, Content = content,
            ContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))),
            SnapshotJson = JsonSerializer.Serialize(new { Buyer = new { Name = Buyer("Name"), TaxCode = Buyer("TaxCode"), Address = Buyer("Address"), Representative = buyerAccount?.FullName, Email = buyerAccount?.Email?.Trim(), SigningAccountId = buyerAccount?.AccountId, SigningAccountName = buyerAccount?.FullName, Contact = Buyer("Contact") },
                Supplier = new { supplier?.SupplierName, supplier?.TaxCode, supplier?.Address, supplier?.LegalRepresentative, supplier?.ContactPerson, supplier?.Email, supplier?.PhoneNumber },
                Crop = new { crop?.CropTypeId, crop?.CropName, crop?.CropCode }, c.ContractMode, c.DeliveryQuantityKg, c.UnitPriceVndPerKg, c.StartDate, c.EndDate, Procurement = p, c.Terms }) };
    }
}
