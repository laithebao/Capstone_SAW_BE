using SAW.Application.Exceptions;

namespace SAW.Application.Features.DistributorOrders;

/// <summary>Versioned SAW wholesale policy. Rates are VND/100 kg; weights are decimal kg.</summary>
public static class WeightPurchasePolicy
{
    public const string Version = "WEIGHT_V2";
    public const decimal MinimumKg = 100m;
    public const decimal IncrementKg = 100m;
    public const decimal CancellationLossPercent = 50m;
    public const decimal MaximumMoney = 9999999999999999.99m;
    public const decimal MaximumWeight = 999999999999999.999m;

    public static bool ValidQuantity(decimal requested, decimal available) =>
        requested > 0 && available > 0 && requested <= available
        && requested <= MaximumWeight && decimal.Round(requested, 3) == requested
        && (requested == available || requested >= MinimumKg && requested % IncrementKg == 0);

    public static decimal Total(decimal weight, decimal pricePer100Kg)
    {
        if (weight <= 0 || weight > MaximumWeight || decimal.Round(weight, 3) != weight
            || pricePer100Kg <= 0 || pricePer100Kg > MaximumMoney || decimal.Round(pricePer100Kg, 2) != pricePer100Kg)
            throw new BadRequestException("Khối lượng hoặc giá bán trên 100 kg không hợp lệ.");
        try
        {
            var total = decimal.Round(checked(weight * pricePer100Kg / 100m), 2, MidpointRounding.AwayFromZero);
            if (total <= 0 || total > MaximumMoney) throw new OverflowException();
            return total;
        }
        catch (OverflowException) { throw new BadRequestException("Giá trị hàng vượt giới hạn lưu trữ hoặc nhỏ hơn đơn vị tiền tối thiểu."); }
    }

    // Compare exact decimal quantities; rounded display percentages never decide cancellation.
    public static bool MustCancel(decimal originalAgreedKg, decimal fulfillableKg) =>
        originalAgreedKg > 0 && fulfillableKg >= 0
        && fulfillableKg <= originalAgreedKg * (100m - CancellationLossPercent) / 100m;

    public static decimal LossPercent(decimal originalAgreedKg, decimal fulfillableKg) =>
        originalAgreedKg > 0 ? Math.Max(0m, (originalAgreedKg - fulfillableKg) / originalAgreedKg * 100m) : 0m;
}
