using System.Text.Json.Serialization;
namespace SAW.Application.Features.DistributorOrders;

public sealed record WeightAmendmentInfo(long Id, long StockAdjustmentId, long OrderDetailId, string ProductName,
    decimal OriginalAgreedWeightKg, decimal PreviousWeightKg, decimal FulfillableWeightKg,
    decimal AgreedPricePer100Kg, decimal PreviousLineTotal, decimal ProposedLineTotal, decimal LossPercent,
    string State, string Reason, DateTime CreatedAt, DateTime? RespondedAt, string? ResponseReason);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WeightAmendmentResponse(Guid RequestId, string Decision, decimal ExpectedWeightKg, string? Reason);
public sealed record OrderAdjustmentLine(long LineId, string ProductName, decimal OriginalWeightKg, decimal WeightKg,
    decimal PricePer100Kg, decimal LineTotal, bool IsCancelled, string? Reason, long? AmendmentId);
public sealed record OrderAdjustmentReview(int Version, bool NeedsConfirmation, string Status, decimal TotalAmount, IReadOnlyList<OrderAdjustmentLine> Lines);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OrderAdjustmentChoice(long LineId, string Decision);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OrderAdjustmentResponse(Guid RequestId, int ExpectedVersion, bool CancelOrder, IReadOnlyList<OrderAdjustmentChoice> Lines, string? Reason);
public interface IWeightAmendmentService
{
    Task<IReadOnlyList<WeightAmendmentInfo>> ListAsync(long orderId, int actor, CancellationToken ct);
    Task RespondAsync(long orderId, long amendmentId, WeightAmendmentResponse request, int actor, CancellationToken ct);
    Task<OrderAdjustmentReview> ReviewAsync(long orderId, int actor, CancellationToken ct);
    Task RespondOrderAsync(long orderId, OrderAdjustmentResponse request, int actor, CancellationToken ct);
}
