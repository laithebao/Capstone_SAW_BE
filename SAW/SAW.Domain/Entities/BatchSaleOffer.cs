namespace SAW.Domain.Entities;

// Distributor catalog pricing is separate from supplier declarations and QC data.
public sealed class BatchSaleOffer
{
    public long ProductBatchId { get; set; }
    public decimal WholeLotPrice { get; set; }
    public decimal? PricePer100Kg { get; set; }
    public string PricingMode { get; set; } = "LEGACY_WHOLE_LOT";
    public decimal? ApprovedRemainderWeightKg { get; set; }
    public long? SourceStockAdjustmentId { get; set; }
    public long? RepricedForAdjustmentId { get; set; }
    public bool IsPublished { get; set; }
    public DateTime UpdatedAt { get; set; }
    public ProductBatch ProductBatch { get; set; } = default!;
}
