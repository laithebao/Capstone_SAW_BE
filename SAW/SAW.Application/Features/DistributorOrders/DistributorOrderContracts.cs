namespace SAW.Application.Features.DistributorOrders;

public sealed record DistributorQuery(string? Search = null, string? Status = null,
    DateOnly? FromDate = null, DateOnly? ToDate = null, int Page = 1, int PageSize = 10);
public sealed record DistributorPage<T>(IReadOnlyList<T> Items, int TotalCount, int Page, int PageSize);
public enum CatalogSort { Newest, PriceAscending, PriceDescending }
public sealed record CatalogLot(long BatchId, string BatchCode, string ProductName, string CropName,
    string SupplierName, string Origin, string? QualityGrade, DateOnly HarvestDate,
    DateOnly? ExpiryDate, decimal WeightKg, decimal WholeLotPrice, string? ImageUrl = null)
{
    public decimal? PricePer100Kg { get; init; }
    public string PricingMode { get; init; } = "LEGACY_WHOLE_LOT";
    public decimal AvailableWeightKg => WeightKg;
}
public sealed record PublicCatalogLot(long BatchId, string BatchCode, string ProductName, string CropName,
    string? QualityGrade, DateOnly? ExpiryDate, decimal WeightKg, decimal WholeLotPrice, string? ImageUrl = null)
{
    public decimal? PricePer100Kg { get; init; }
    public string PricingMode { get; init; } = "LEGACY_WHOLE_LOT";
    public decimal AvailableWeightKg => WeightKg;
}
public sealed record DistributorLotDetail(long BatchId, string BatchCode, string ProductName, string CropName,
    string CategoryName, string SupplierName, string Origin, string Province, string District, string Ward,
    string? QualityGrade, DateOnly HarvestDate, DateOnly? ExpiryDate, decimal WeightKg, decimal? WholeLotPrice,
    string BatchStatus, bool CanPurchase, string? PackagingType, int? PackageCount, decimal? PackageUnitWeightKg,
    decimal? MinTempC, decimal? MaxTempC, decimal? MinHumidityPct, decimal? MaxHumidityPct,
    string? QcResult, DateTime? QcCompletedAt, string? InspectionStandardName, int? InspectionStandardVersionNo, string? ImageUrl = null)
{
    public decimal? PricePer100Kg { get; init; }
    public string PricingMode { get; init; } = "LEGACY_WHOLE_LOT";
    public decimal AvailableWeightKg => WeightKg;
}
public sealed record SelectedLot(long BatchId, decimal ExpectedPrice, decimal ExpectedWeightKg)
{
    public decimal? RequestedWeightKg { get; init; }
    public decimal? ExpectedPricePer100Kg { get; init; }
}
public sealed record CreateDistributorOrderRequest(Guid RequestId, List<SelectedLot> Lots,
    string DeliveryAddress, string ContactPhone, DateOnly? ExpectedDeliveryDate, string? Note)
{
    public string? AcceptedPolicyVersion { get; init; }
}
public sealed record DistributorOrderLine(long BatchId, string BatchCode, string ProductName,
    decimal WeightKg, decimal WholeLotPrice, decimal? OriginalWeightKg = null, decimal? OriginalWholeLotPrice = null, bool IsDeliveryRefused = false)
{
    public decimal? AgreedPricePer100Kg { get; init; }
    public decimal LineTotal => WholeLotPrice;
    public bool IsCancelled { get; init; }
    public string? CancellationReason { get; init; }
}
public sealed record DistributorOrderEvent(string? OldStatus, string NewStatus, DateTime ChangedAt, string? Reason);
public sealed record DistributorOrderSummary(long Id, string OrderCode, string Status, int LotCount,
    decimal TotalAmount, DateTime CreatedAt, DateOnly? ExpectedDeliveryDate, string? WorkState = null);
public sealed record DistributorOrderDetail(long Id, string OrderCode, string Status,
    string DeliveryAddress, string? ContactPhone, DateOnly? ExpectedDeliveryDate, string? Note,
    decimal TotalAmount, DateTime CreatedAt, DateTime? ApprovedAt, string? RejectionReason,
    string? CancellationReason, DateTime? ReceivedAt, bool CanCancel, bool CanConfirmReceipt,
    IReadOnlyList<DistributorOrderLine> Lines, IReadOnlyList<DistributorOrderEvent> History);

public interface IDistributorOrderRepository
{
    Task<DistributorPage<PublicCatalogLot>> PublicCatalogAsync(DistributorQuery query, CancellationToken ct);
    Task<DistributorDashboard> DashboardAsync(int accountId, CancellationToken ct);
    Task<DistributorPage<CatalogLot>> CatalogAsync(int accountId, DistributorQuery query, CancellationToken ct,
        CatalogSort sort = CatalogSort.Newest);
    Task<DistributorLotDetail> LotAsync(int accountId, long id, CancellationToken ct);
    /// <summary>True when the lot is currently on sale, or the distributor has ordered it before.</summary>
    Task<bool> CanViewLotAsync(int accountId, long id, CancellationToken ct);
    Task<DistributorPage<DistributorOrderSummary>> ListAsync(int accountId, DistributorQuery query, CancellationToken ct);
    Task<DistributorOrderDetail> GetAsync(int accountId, long id, CancellationToken ct);
    Task<DistributorOrderDetail> CreateAsync(int accountId, CreateDistributorOrderRequest request, CancellationToken ct);
    Task<DistributorOrderDetail> CancelAsync(int accountId, long id, CancellationToken ct);
    Task<DistributorOrderDetail> ConfirmReceiptAsync(int accountId, long id, CancellationToken ct);
}

public interface IDistributorOrderService : IDistributorOrderRepository { }

public sealed record DistributorDashboard(int PendingOrders, int SuccessfulOrders, int CancelledOrders,
    decimal TotalSpent, IReadOnlyList<DistributorOrderSummary> RecentOrders);
