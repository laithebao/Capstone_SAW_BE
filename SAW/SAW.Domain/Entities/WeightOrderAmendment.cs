namespace SAW.Domain.Entities;

// Versioned per-line stock-loss decision. The original price and weight are immutable evidence.
public sealed class WeightOrderAmendment
{
    public long Id { get; set; }
    public long StockAdjustmentId { get; set; }
    public long OrderDetailId { get; set; }
    public OrderDetail OrderDetail { get; set; } = null!;
    public decimal OriginalAgreedWeightKg { get; set; }
    public decimal PreviousWeightKg { get; set; }
    public decimal FulfillableWeightKg { get; set; }
    public decimal AgreedPricePer100Kg { get; set; }
    public decimal PreviousLineTotal { get; set; }
    public decimal ProposedLineTotal { get; set; }
    public decimal CancellationThresholdPercent { get; set; }
    public string State { get; set; } = "PENDING_CUSTOMER";
    public string Reason { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? RespondedAt { get; set; }
    public int? RespondedByAccountId { get; set; }
    public string? ResponseReason { get; set; }
}
