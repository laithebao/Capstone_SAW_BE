namespace SAW.Application.Features.WarehouseInventory;

public sealed record InventoryLocationLevel(
    int LocationId,
    string LocationCode,
    string ZoneName,
    string? RackName,
    string? BinName,
    string LocationStatus,
    decimal QuantityOnHandKg,
    decimal ReservedQuantityKg,
    decimal AvailableQuantityKg,
    decimal? MaxWeightKg,
    decimal? UtilizationPercent,
    int BatchCount,
    int LowStockItemCount,
    DateTime? LastUpdatedAt);

public sealed record WarehouseInventoryLevelChart(
    decimal TotalOnHandKg,
    decimal TotalAvailableKg,
    decimal TotalReservedKg,
    int ActiveLocationCount,
    int LowStockItemCount,
    DateTime GeneratedAt,
    IReadOnlyList<InventoryLocationLevel> Locations);

public sealed record WarehouseCapacityLocation(
    int LocationId,
    string LocationCode,
    string ZoneName,
    decimal UsedWeightKg,
    decimal? MaxWeightKg,
    decimal? AvailableWeightKg,
    decimal? UtilizationPercent,
    string Status);

public sealed record WarehouseCapacityChart(
    decimal UsedWeightKg,
    decimal ConfiguredCapacityKg,
    decimal AvailableWeightKg,
    decimal UtilizationPercent,
    int NearCapacityCount,
    int OvercrowdedCount,
    DateTime GeneratedAt,
    IReadOnlyList<WarehouseCapacityLocation> Locations);

public sealed record ProductQualityDistributionItem(
    string Grade,
    int BatchCount,
    decimal QuantityOnHandKg,
    decimal Percentage);

public sealed record ProductQualityDistributionChart(
    int TotalBatchCount,
    decimal TotalQuantityOnHandKg,
    int GradedBatchCount,
    int UngradedBatchCount,
    string? LeadingGrade,
    DateTime GeneratedAt,
    IReadOnlyList<ProductQualityDistributionItem> Grades);

public sealed record WarehouseSaleOfferItem(
    long BatchId,
    string BatchCode,
    string ProductName,
    string CropName,
    string? QualityGrade,
    string BatchStatus,
    decimal VerifiedWeightKg,
    decimal AvailableWeightKg,
    decimal? WholeLotPrice,
    bool IsPublished,
    bool CanPublish,
    string? IneligibilityReason,
    DateTime? UpdatedAt,
    bool IsSold = false,
    bool IsPendingApproval = false, bool RequiresRepricing = false, string? PublicationSnapshot = null)
{
    public decimal? PricePer100Kg { get; init; }
    public string PricingMode { get; init; } = "LEGACY_WHOLE_LOT";
    public decimal OnHandWeightKg { get; init; }
    public decimal ReservedWeightKg { get; init; }
    public decimal IssuedWeightKg { get; init; }
}

public sealed record WarehouseSaleOfferPage(
    IReadOnlyList<WarehouseSaleOfferItem> Items, int TotalCount, int Page, int PageSize);

public sealed record WarehouseSaleOfferUpdateRequest(decimal WholeLotPrice, bool IsPublished, string? ExpectedSnapshot = null)
{
    public decimal? PricePer100Kg { get; init; }
}

public sealed record WarehouseDistributorOrderLine(
    long OrderDetailId, string ProductName, string? BatchCode, decimal RequestedWeightKg,
    decimal AvailableWeightKg, decimal UnitPrice, decimal ApprovedWeightKg, bool StockAvailable)
{
    public decimal? AgreedPricePer100Kg { get; init; }
    public decimal ReservedWeightKg { get; init; }
}

public sealed record WarehouseDistributorOrderSummary(
    long Id, string OrderCode, string Status, string DistributorName, int LineCount,
    decimal TotalAmount, DateTime CreatedAt, bool StockAvailable);

public sealed record WarehouseDistributorOrderPage(
    IReadOnlyList<WarehouseDistributorOrderSummary> Items, int TotalCount, int Page, int PageSize);

public sealed record WarehouseDistributorOrderDetail(
    long Id, string OrderCode, string Status, string DistributorName, decimal TotalAmount,
    DateTime CreatedAt, DateOnly? ExpectedDeliveryDate, string DeliveryAddress, string? ContactPhone, string? OrderNote, bool StockAvailable,
    IReadOnlyList<WarehouseDistributorOrderLine> Lines, string? CancellationReason = null, IReadOnlyList<WarehouseOrderAdjustment>? Adjustments = null)
{
    public string? DistributorCode { get; init; }
    public string? ReceiverName { get; init; }
    public DateTime? ApprovedAt { get; init; }
    public DateTime? ReceivedAt { get; init; }
    public string? RejectionReason { get; init; }
    public IReadOnlyList<WarehouseOrderEvent> History { get; init; } = [];
}
public sealed record WarehouseOrderEvent(string? OldStatus, string NewStatus, DateTime ChangedAt, string? Reason, string? ActorName);
public sealed record WarehouseOrderAdjustment(long Id, string Code, string State);

public interface IWarehouseInventoryRepository
{
    Task<WarehouseInventoryLevelChart> GetLevelChartAsync(CancellationToken ct);
    Task<WarehouseCapacityChart> GetCapacityChartAsync(CancellationToken ct);
    Task<ProductQualityDistributionChart> GetQualityDistributionChartAsync(CancellationToken ct);
    Task<WarehouseSaleOfferPage> GetSaleOffersAsync(string? search, int page, int pageSize, CancellationToken ct);
    Task<WarehouseSaleOfferItem> UpdateSaleOfferAsync(long batchId, WarehouseSaleOfferUpdateRequest request, CancellationToken ct);
    Task<WarehouseDistributorOrderPage> GetDistributorOrdersAsync(string? status, int page, int pageSize, CancellationToken ct, string? search = null);
    Task<WarehouseDistributorOrderDetail> GetDistributorOrderAsync(long id, CancellationToken ct);
    Task<WarehouseDistributorOrderDetail> ApproveDistributorOrderAsync(int actorAccountId, long id, CancellationToken ct);
    Task<WarehouseDistributorOrderDetail> RejectDistributorOrderAsync(int actorAccountId, long id, string reason, CancellationToken ct);
}

public interface IWarehouseInventoryService
{
    Task<WarehouseInventoryLevelChart> GetLevelChartAsync(CancellationToken ct);
    Task<WarehouseCapacityChart> GetCapacityChartAsync(CancellationToken ct);
    Task<ProductQualityDistributionChart> GetQualityDistributionChartAsync(CancellationToken ct);
    Task<WarehouseSaleOfferPage> GetSaleOffersAsync(string? search, int page, int pageSize, CancellationToken ct);
    Task<WarehouseSaleOfferItem> UpdateSaleOfferAsync(long batchId, WarehouseSaleOfferUpdateRequest request, CancellationToken ct);
    Task<WarehouseDistributorOrderPage> GetDistributorOrdersAsync(string? status, int page, int pageSize, CancellationToken ct, string? search = null);
    Task<WarehouseDistributorOrderDetail> GetDistributorOrderAsync(long id, CancellationToken ct);
    Task<WarehouseDistributorOrderDetail> ApproveDistributorOrderAsync(int actorAccountId, long id, CancellationToken ct);
    Task<WarehouseDistributorOrderDetail> RejectDistributorOrderAsync(int actorAccountId, long id, string reason, CancellationToken ct);
}
