namespace SAW.Application.Features.SpoilageForecast;

/// <summary>
/// Giải pháp do AI đề xuất, gắn với một nguyên nhân đã được kiểm chứng.
/// Không phải quy trình đã duyệt; người quản lý quyết định có làm hay không.
/// </summary>
public sealed record ForecastActionItem(
    string Text,        // Việc cụ thể
    int CauseIndex,     // Chỉ số (từ 0) của nguyên nhân trong danh sách Causes của lô
    string OwnerRole,   // WAREHOUSE_MANAGER | OPERATION_STAFF | QC_STAFF | ADMINISTRATOR (bản ghi cũ có thể là OPERATION)
    string Reason,      // Vì sao việc này giải quyết nguyên nhân
    string ActionCode = "" // Mã việc trong danh mục chức năng SAW (rỗng ở bản ghi cũ)
);

/// <summary>Số liệu gốc trong cơ sở dữ liệu làm căn cứ cho một nguyên nhân.</summary>
public sealed record ForecastEvidenceItem(string FactKey, string Label, string Value, string? Unit);

/// <summary>Đoạn tài liệu tham chiếu được trích dẫn cho một nguyên nhân.</summary>
public sealed record ForecastSourceItem(string ChunkId, string Title, string SourceFile, string Excerpt);

public sealed record ForecastCauseItem(
    string Text,
    IReadOnlyList<ForecastEvidenceItem> Evidence,
    IReadOnlyList<ForecastSourceItem> Sources);

public sealed record ForecastDataGapItem(string FactKey, string Label);

/// <summary>Một số liệu của lô mà AI đã nhận (đọc từ bảng số liệu đã lưu), để người dùng đối chiếu đầy đủ.</summary>
public sealed record ForecastFactItem(string Key, string Label, string Value, string? Unit);

/// <summary>Cảnh báo chất lượng dữ liệu của lô do hệ thống tính (không do AI).</summary>
public sealed record ForecastDataQualityItem(string Code, string Message);
