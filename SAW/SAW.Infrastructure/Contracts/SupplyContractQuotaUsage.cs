using SAW.Domain.Entities;

namespace SAW.Infrastructure.Contracts;

internal static class SupplyContractQuotaUsage
{
    // Materialize this projection before summing: SQL Server does not allow SUM over
    // the correlated receipt aggregate. Receipt weights are kg, irrespective of Unit.
    public static IQueryable<ContractBatchUsage> ForContractQuota(this IQueryable<ProductBatch> batches) =>
        batches.Select(batch => new ContractBatchUsage(
            batch.ExpectedDeliveryDate, batch.BatchStatus, batch.WeightInKg, batch.VerifiedWeightInKg,
            batch.GoodsReceipts.Where(receipt => receipt.ReceiptStatus == "COMMITTED")
                .Sum(receipt => (decimal?)receipt.WeightInKg) ?? 0m));
}

internal sealed record ContractBatchUsage(
    DateOnly? ExpectedDeliveryDate, string BatchStatus, decimal DeclaredWeightKg,
    decimal? VerifiedWeightKg, decimal DeliveredQuantityKg)
{
    // A draft receipt is not delivery. Reserve the latest receiving weight until
    // storage commits; rejection/cancellation releases the reservation entirely.
    public decimal PendingQuantityKg => DeliveredQuantityKg > 0m ? 0m : BatchStatus switch
    {
        "PENDING_PREDECLARATION" or "SUBMITTED" or "PENDING_QC" or "QC_IN_PROGRESS" or "APPROVED_FOR_STORAGE"
            => VerifiedWeightKg ?? DeclaredWeightKg,
        _ => 0m
    };

    // Committed deliveries stay credited after selling, moving or disposing stock.
    public decimal UsedQuantityKg => DeliveredQuantityKg + PendingQuantityKg;
}
