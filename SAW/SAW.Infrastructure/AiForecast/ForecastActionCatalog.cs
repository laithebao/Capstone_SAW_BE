using System.Text;

namespace SAW.Infrastructure.AiForecast;

/// <summary>Một việc có thật trong SAW mà AI được phép đề xuất, kèm vai trò làm được việc đó.</summary>
/// <param name="Code">Mã việc AI phải chọn (enum trong schema).</param>
/// <param name="OwnerRole">Vai trò SAW duy nhất làm được việc này (mã vai trò chính thức).</param>
/// <param name="Description">Việc cụ thể và chức năng SAW tương ứng.</param>
/// <param name="Condition">Điều kiện áp dụng (đưa cho AI đọc).</param>
/// <param name="NeedsNotExpired">Việc chỉ làm được với lô còn hạn công bố (hệ thống chặn lô đã hết hạn).</param>
public sealed record ForecastActionDefinition(
    string Code, string OwnerRole, string Description, string Condition, bool NeedsNotExpired = false);

/// <summary>
/// Danh mục việc AI được đề xuất, lấy từ chức năng và phân quyền thật của SAW (xem knowledge/saw-system-workflows.md).
/// AI chỉ chọn mã việc trong danh mục; vai trò thực hiện do danh mục quyết định, không do AI tự gán.
/// Khi SAW thêm hoặc đổi chức năng, cập nhật danh mục này cùng tài liệu nghiệp vụ.
/// </summary>
public static class ForecastActionCatalog
{
    public const string RecordEnvironmentLog = "RECORD_ENV_LOG";
    public const string CheckStorageArea = "CHECK_STORAGE_AREA";
    public const string ReviewSaleOffer = "REVIEW_SALE_OFFER";
    public const string ApprovePendingOrders = "APPROVE_PENDING_ORDERS";
    public const string PickAndIssueOrders = "PICK_AND_ISSUE_ORDERS";
    public const string CreateStockCount = "CREATE_STOCK_COUNT";
    public const string CreateDisposalRequest = "CREATE_DISPOSAL_REQUEST";
    public const string ReviewStockAdjustment = "REVIEW_STOCK_ADJUSTMENT";
    public const string ReviewCropStandard = "REVIEW_CROP_STANDARD";

    public static readonly IReadOnlyList<ForecastActionDefinition> All =
    [
        new(RecordEnvironmentLog, "QC_STAFF",
            "Đo thực tế và ghi nhận thêm nhật ký nhiệt độ, độ ẩm của lô (chức năng nhật ký môi trường).",
            "Khi dữ liệu nhiệt ẩm ít, cũ hoặc lệch dải. Chỉ QC_STAFF nhập được."),
        new(CheckStorageArea, "WAREHOUSE_MANAGER",
            "Kiểm tra thực tế khu vực lưu kho (thông gió, thiết bị làm lạnh, độ kín, đọng nước) rồi xử lý ngoài hệ thống.",
            "Khi nhiệt độ hoặc độ ẩm đo được ngoài dải. SAW không điều khiển thiết bị."),
        new(ReviewSaleOffer, "WAREHOUSE_MANAGER",
            "Xem lại giá bán VND/100 kg và công bố bán lô để đẩy nhanh tiêu thụ.",
            "Chỉ với lô còn hạn công bố; không áp dụng cho lô quá hạn, lô đang có đơn chờ duyệt hoặc đã được mua.",
            NeedsNotExpired: true),
        new(ApprovePendingOrders, "WAREHOUSE_MANAGER",
            "Duyệt sớm các đơn đang chờ duyệt có chứa lô này.",
            "Chỉ với lô còn hạn công bố và đang có đơn chờ.", NeedsNotExpired: true),
        new(PickAndIssueOrders, "OPERATION_STAFF",
            "Ưu tiên soạn hàng và lập phiếu xuất kho cho các đơn đã giữ hàng của lô này.",
            "Chỉ với lô còn hạn công bố; hệ thống không soạn hay xuất lô đã hết hạn.", NeedsNotExpired: true),
        new(CreateStockCount, "OPERATION_STAFF",
            "Lập phiếu kiểm đếm (COUNT) để khai khối lượng thực đếm của lô.",
            "Khi nghi hao hụt khối lượng. Phiếu phải được WAREHOUSE_MANAGER duyệt."),
        new(CreateDisposalRequest, "OPERATION_STAFF",
            "Lập phiếu loại bỏ lô (DISPOSAL, loại DAMAGE hoặc SPOILAGE, kèm ảnh bằng chứng và lý do).",
            "Khi lô đã hư hỏng hoặc đã quá hạn công bố. Phiếu phải được WAREHOUSE_MANAGER duyệt."),
        new(ReviewStockAdjustment, "WAREHOUSE_MANAGER",
            "Duyệt hoặc từ chối phiếu kiểm đếm hoặc phiếu loại bỏ do OPERATION_STAFF lập.",
            "Chỉ sau khi OPERATION_STAFF đã lập phiếu."),
        new(ReviewCropStandard, "ADMINISTRATOR",
            "Rà soát dải nhiệt ẩm và hạn lưu kho khuyến nghị của loại nông sản trong danh mục loại nông sản.",
            "Khi dải chuẩn của loại có vẻ không hợp lý. Dải đặt riêng trên lô do nhà cung cấp khai báo."),
    ];

    public static IReadOnlyList<string> Codes { get; } = All.Select(a => a.Code).ToArray();

    public static ForecastActionDefinition? Find(string? code) =>
        code is null ? null : All.FirstOrDefault(a => string.Equals(a.Code, code.Trim(), StringComparison.Ordinal));

    /// <summary>Khối văn bản liệt kê danh mục cho lời nhắc (một nguồn duy nhất với danh mục thật).</summary>
    public static string ToPromptBlock()
    {
        var sb = new StringBuilder();
        foreach (var a in All)
            sb.AppendLine($"- {a.Code} (người làm: {a.OwnerRole}): {a.Description} {a.Condition}");
        return sb.ToString().TrimEnd();
    }
}
