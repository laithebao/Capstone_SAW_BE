using System.Text.Json.Serialization;
namespace SAW.Application.Features.DistributorOrders;

public sealed record WeightAmendmentInfo(long Id, long StockAdjustmentId, long OrderDetailId, string ProductName,
    decimal OriginalAgreedWeightKg, decimal PreviousWeightKg, decimal FulfillableWeightKg,
    decimal AgreedPricePer100Kg, decimal PreviousLineTotal, decimal ProposedLineTotal, decimal LossPercent,
    string State, string Reason, DateTime CreatedAt, DateTime? RespondedAt, string? ResponseReason);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WeightAmendmentResponse(Guid RequestId, string Decision, decimal ExpectedWeightKg, string? Reason);
public interface IWeightAmendmentService
{
    Task<IReadOnlyList<WeightAmendmentInfo>> ListAsync(long orderId, int actor, CancellationToken ct);
    Task RespondAsync(long orderId, long amendmentId, WeightAmendmentResponse request, int actor, CancellationToken ct);
}
