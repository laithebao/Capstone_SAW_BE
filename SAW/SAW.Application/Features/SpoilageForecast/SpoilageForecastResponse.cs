namespace SAW.Application.Features.SpoilageForecast;

/// <summary>Trạng thái nhận định của một lô.</summary>
public static class SpoilageAssessmentStatus
{
    /// <summary>AI nêu nguy cơ, còn nguyên nhân kiểm chứng được.</summary>
    public const string AtRisk = "AT_RISK";

    /// <summary>AI không nêu nguy cơ, kèm lý do dẫn số liệu.</summary>
    public const string NotAtRisk = "NOT_AT_RISK";

    /// <summary>AI có nhận định nhưng không còn căn cứ kiểm chứng được nên không hiển thị.</summary>
    public const string NoBasis = "NO_BASIS";

    /// <summary>Chưa xét được (AI hoặc kho tài liệu lỗi).</summary>
    public const string Unassessed = "UNASSESSED";

    /// <summary>Bản ghi của chức năng dự báo cũ, không còn dùng.</summary>
    public const string Legacy = "LEGACY";
}

/// <summary>
/// Nhận định của AI cho một lô. Không có mức rủi ro, phần trăm hao hụt hay điểm số;
/// các lô được sắp theo mã lô, không xếp hạng.
/// </summary>
public sealed record SpoilageForecastResponse(
    long ProductBatchId,
    string BatchCode,
    string ProductName,
    string CropName,
    string? QualityGrade,
    string Status,
    bool AtRisk,
    IReadOnlyList<ForecastCauseItem> Causes,
    IReadOnlyList<ForecastActionItem> Actions,
    IReadOnlyList<ForecastDataGapItem> DataGaps,
    string? NotAtRiskReason,
    DateTimeOffset GeneratedAt,
    bool IsFromCache,
    string ModelVersion,
    IReadOnlyList<ForecastFactItem>? Facts = null,               // Toàn bộ số liệu AI đã nhận cho lô
    IReadOnlyList<ForecastDataQualityItem>? DataQuality = null   // Cảnh báo chất lượng dữ liệu (hệ thống tính)
);

/// <summary>Kết quả của một lần phân tích toàn kho.</summary>
public sealed record SpoilageForecastEnvelope(
    int EligibleBatchCount,     // Số lô IN_STOCK còn tồn
    int AssessedBatchCount,     // Số lô AI đã xét
    int UnassessedBatchCount,   // Số lô chưa xét được hoặc chưa được chạy
    DateTimeOffset? GeneratedAt,
    IReadOnlyList<SpoilageForecastResponse> Batches
);
