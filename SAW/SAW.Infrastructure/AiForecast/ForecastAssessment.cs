namespace SAW.Infrastructure.AiForecast;

/// <summary>Kết quả cuối cùng của một lô sau khi AI nhận định và validator kiểm tra.</summary>
public enum AssessmentStatus
{
    /// <summary>AI nêu nguy cơ và còn ít nhất một nguyên nhân kiểm chứng được.</summary>
    AtRisk,

    /// <summary>AI không nêu nguy cơ, kèm lý do có dẫn số liệu kiểm chứng được.</summary>
    NotAtRisk,

    /// <summary>
    /// AI có nhận định nhưng không còn căn cứ kiểm chứng được (hoặc không nêu lý do hợp lệ),
    /// nên hệ thống không hiển thị nhận định đó.
    /// </summary>
    NoBasis,

    /// <summary>Chưa xét được (AI hoặc kho tài liệu lỗi, hoặc phản hồi không hợp lệ).</summary>
    Unassessed
}

public sealed record AssessmentEvidence(string FactKey, string Label, string Value, string? Unit);

public sealed record AssessmentCause(
    string Text,
    IReadOnlyList<AssessmentEvidence> Evidence,
    IReadOnlyList<string> CitationChunkIds);

public sealed record AssessmentAction(string Text, int CauseIndex, string OwnerRole, string Reason, string ActionCode = "");

public sealed record AssessmentDataGap(string FactKey, string Label);

/// <summary>Một mục AI nêu nhưng bị validator loại, kèm lý do (lưu để truy vết).</summary>
public sealed record DiscardedItem(string Kind, string Reason, string? Detail);

public sealed record BatchAssessment(
    long ProductBatchId,
    AssessmentStatus Status,
    IReadOnlyList<AssessmentCause> Causes,
    IReadOnlyList<AssessmentAction> Actions,
    IReadOnlyList<AssessmentDataGap> DataGaps,
    string? NotAtRiskReason,
    IReadOnlyList<AssessmentEvidence> NotAtRiskEvidence,
    IReadOnlyList<DiscardedItem> Discarded,
    string? RawJson)
{
    public static BatchAssessment Unassessed(long productBatchId, string reason) => new(
        productBatchId, AssessmentStatus.Unassessed, [], [], [], null, [],
        [new DiscardedItem("assessment", reason, null)], null);
}
