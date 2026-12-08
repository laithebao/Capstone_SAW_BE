using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Application.Features.SupplyContracts;

namespace SAW.Test.Application.ProcurementAndWeight;

public sealed class ProcurementAndWeightPolicyTests
{
    [Theory]
    [InlineData(1000, 100, true)] [InlineData(1000, 200, true)] [InlineData(1000, 300, true)]
    [InlineData(1000, 150, false)] [InlineData(1000, 1000, true)] [InlineData(1000, 1100, false)]
    [InlineData(112, 100, true)] [InlineData(112, 112, true)] [InlineData(112, 12, false)]
    [InlineData(112, 101, false)] [InlineData(112, 200, false)] [InlineData(12, 12, true)]
    [InlineData(12, 10, false)] [InlineData(12, 100, false)] [InlineData(75, 75, true)]
    [InlineData(75, 50, false)] [InlineData(0, 0, false)] [InlineData(112.5, 112.5, true)]
    [InlineData(12.375, 12.375, true)] [InlineData(12.375, 12, false)]
    public void Quantity_rules_include_decimal_MAX(decimal available, decimal requested, bool valid) =>
        Assert.Equal(valid, WeightPurchasePolicy.ValidQuantity(requested, available));

    [Theory]
    [InlineData(100, 2000000)] [InlineData(200, 4000000)] [InlineData(112, 2240000)]
    [InlineData(12, 240000)] [InlineData(75, 1500000)] [InlineData(12.375, 247500)]
    public void Price_is_per_100kg_and_never_procurement_price(decimal kg, decimal total) =>
        Assert.Equal(total, WeightPurchasePolicy.Total(kg, 2000000));

    [Fact]
    public void Round_only_final_money_and_guard_overflow()
    {
        Assert.Equal(0.02m, WeightPurchasePolicy.Total(1.5m, 1m));
        Assert.Throws<BadRequestException>(() => WeightPurchasePolicy.Total(1000, WeightPurchasePolicy.MaximumMoney));
        Assert.Throws<BadRequestException>(() => WeightPurchasePolicy.Total(0.001m, 0.01m));
    }

    [Theory]
    [InlineData(100, false)] [InlineData(95, false)] [InlineData(70, false)] [InlineData(51, false)]
    [InlineData(50.001, false)] [InlineData(50, true)] [InlineData(49.999, true)]
    [InlineData(10, true)] [InlineData(5, true)] [InlineData(0, true)]
    public void Loss_boundary_uses_original_line_and_exact_decimal(decimal remaining, bool cancel) =>
        Assert.Equal(cancel, WeightPurchasePolicy.MustCancel(100, remaining));

    [Fact]
    public void Loss_is_order_scoped_and_cumulative()
    {
        Assert.False(WeightPurchasePolicy.MustCancel(300, 250));
        Assert.True(WeightPurchasePolicy.MustCancel(300, 100));
        Assert.False(WeightPurchasePolicy.MustCancel(100, 80));
        Assert.True(WeightPurchasePolicy.MustCancel(100, 45));
        Assert.Equal(55m, WeightPurchasePolicy.LossPercent(100, 45));
    }

    private static ProcurementTerms Terms => new(new(2027, 1, 1), new(2027, 1, 2),
        "QC", "Chuyển khoản", "30 ngày sau nghiệm thu", "Kho", "Bên B vận chuyển", "Theo quy cách", "Đại diện", "Ủy quyền", "Chủ thể", "Tự đại diện", SevereShortfallThresholdPercent: 50);

    [Theory]
    [InlineData(100, "WITHIN_TOLERANCE")] [InlineData(99, "WITHIN_TOLERANCE")]
    [InlineData(95, "WITHIN_TOLERANCE")] [InlineData(90, "WITHIN_TOLERANCE")]
    [InlineData(89.999, "SHORTFALL")] [InlineData(70, "SHORTFALL")] [InlineData(50, "SHORTFALL")]
    [InlineData(49.999, "SEVERE")] [InlineData(10, "SEVERE")] [InlineData(0, "TOTAL_LOSS")]
    [InlineData(150, "SURPLUS")]
    public void Crop_quantity_boundaries_are_contract_terms(decimal quantity, string classification) =>
        Assert.Equal(classification, Terms.Classify(100, quantity));

    [Fact]
    public void Contract_can_last_two_years_without_automatic_recurring_deliveries()
    {
        Terms.Validate(new(2026, 12, 8), new(2028, 12, 8));
        Assert.Throws<BadRequestException>(() => Terms.Validate(new(2027, 1, 2), new(2028, 12, 8)));
        Assert.Throws<BadRequestException>(() => (Terms with { SevereShortfallThresholdPercent = 90 }).Validate(new(2026, 12, 8), new(2028, 12, 8)));
    }

    [Fact]
    public void Simple_contract_only_requires_tolerance_and_does_not_invent_dates_or_a_severe_threshold()
    {
        var simple = System.Text.Json.JsonSerializer.Deserialize<ProcurementTerms>("{\"QuantityTolerancePercent\":10}")!;
        simple.Validate(new(2026, 12, 8), new(2027, 1, 8));
        Assert.Null(simple.ExpectedHarvestDate); Assert.Null(simple.ExpectedDeliveryDate);
        Assert.Equal(0, simple.SevereShortfallThresholdPercent);
        Assert.Equal("WITHIN_TOLERANCE", simple.Classify(100, 90));
        Assert.Equal("SHORTFALL", simple.Classify(100, 89.999m));
        Assert.Equal("SHORTFALL", simple.Classify(100, 48));
        Assert.Equal("WITHIN_TOLERANCE", (simple with { QuantityTolerancePercent = 15 }).Classify(100, 85));
        Assert.Throws<BadRequestException>(() => (simple with { QuantityTolerancePercent = -1 }).Validate(new(2026, 12, 8), new(2027, 1, 8)));
        Assert.Throws<BadRequestException>(() => (simple with { QuantityTolerancePercent = 10.001m }).Validate(new(2026, 12, 8), new(2027, 1, 8)));
    }
}
