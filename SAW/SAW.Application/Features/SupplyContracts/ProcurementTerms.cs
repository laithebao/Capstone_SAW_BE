using SAW.Application.Exceptions;

namespace SAW.Application.Features.SupplyContracts;

public sealed record ProcurementTerms(
    DateOnly? ExpectedHarvestDate = null,
    DateOnly? ExpectedDeliveryDate = null,
    string QualityRequirements = "",
    string PaymentMethod = "",
    string PaymentDeadline = "",
    string DeliveryLocation = "",
    string TransportResponsibilities = "",
    string PackagingRequirements = "",
    string BuyerRepresentativeCapacity = "",
    string BuyerAuthorityBasis = "",
    string SupplierRepresentativeCapacity = "",
    string SupplierAuthorityBasis = "",
    decimal QuantityTolerancePercent = 10m,
    decimal SevereShortfallThresholdPercent = 0m,
    int? GrowingAreaId = null)
{
    public void Validate(DateOnly start, DateOnly deadline)
    {
        if (ExpectedHarvestDate < start || ExpectedHarvestDate > deadline || ExpectedDeliveryDate < start
            || ExpectedDeliveryDate < ExpectedHarvestDate || ExpectedDeliveryDate > deadline)
            throw new BadRequestException("Ngày thu hoạch phải từ ngày hiệu lực; ngày giao không trước thu hoạch và không sau hạn cuối hợp đồng.");
        if (QuantityTolerancePercent < 0 || QuantityTolerancePercent >= 50
            || SevereShortfallThresholdPercent < 0 || SevereShortfallThresholdPercent >= 100 - QuantityTolerancePercent
            || decimal.Round(QuantityTolerancePercent, 2) != QuantityTolerancePercent
            || decimal.Round(SevereShortfallThresholdPercent, 2) != SevereShortfallThresholdPercent)
            throw new BadRequestException("Dung sai sản lượng không hợp lệ (từ 0 đến dưới 50%, tối đa 2 chữ số thập phân).");
        foreach (var value in new[] { QualityRequirements, PaymentMethod, PaymentDeadline, DeliveryLocation,
                     TransportResponsibilities, PackagingRequirements, BuyerRepresentativeCapacity, BuyerAuthorityBasis,
                     SupplierRepresentativeCapacity, SupplierAuthorityBasis })
            if (value?.Trim().Length > 1000)
                throw new BadRequestException("Điều khoản bổ sung không được vượt quá 1.000 ký tự mỗi mục.");
        if (GrowingAreaId is <= 0) throw new BadRequestException("Vùng trồng không hợp lệ.");
    }

    public string Classify(decimal committedKg, decimal expectedKg)
    {
        if (committedKg <= 0 || expectedKg < 0 || decimal.Round(expectedKg, 3) != expectedKg)
            throw new BadRequestException("Sản lượng phải hợp lệ và có tối đa 3 chữ số thập phân.");
        if (expectedKg == 0) return "TOTAL_LOSS";
        if (expectedKg > committedKg) return "SURPLUS";
        if (expectedKg < committedKg * SevereShortfallThresholdPercent / 100m) return "SEVERE";
        return expectedKg >= committedKg * (100m - QuantityTolerancePercent) / 100m ? "WITHIN_TOLERANCE" : "SHORTFALL";
    }
}
