using SAW.Application.Exceptions;
using SAW.Application.Features.StockAdjustments;

namespace SAW.Test.Application.StockAdjustments;

public sealed class WeightLossPricingTests
{
    private static WeightLossImpact Impact(long id, string action = "PROPOSE", long order = 1) =>
        new(order, id, "PO", "RESERVED", 100, 100, 95, 5, 3000000, 3000000, action == "NO_CHANGE" ? 3000000 : 0, action)
        { ProposedOrderTotal = 3000000, RequiresManagerPrice = action == "PROPOSE" };

    [Fact]
    public void Uses_manager_amounts_and_keeps_other_lines_and_orders()
    {
        var rows = WeightLossPricing.Apply([Impact(1), Impact(2, "NO_CHANGE"), Impact(3, order: 2)], [new(1, 2900000), new(3, 2700000)]);
        Assert.Equal(2900000, rows[0].ProposedLineTotal);
        Assert.Equal(5900000, rows[0].ProposedOrderTotal);
        Assert.Equal(3000000, rows[1].ProposedLineTotal);
        Assert.Equal(5700000, rows[2].ProposedOrderTotal);
        Assert.All(rows, row => Assert.False(row.RequiresManagerPrice));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("foreign")]
    [InlineData("unchanged")]
    [InlineData("cancelled")]
    public void Rejects_incomplete_or_unrelated_prices(string scenario)
    {
        var rows = new[] { Impact(1), Impact(2, "NO_CHANGE"), Impact(3, "CANCEL_LINE") };
        AdjustmentLinePrice[] prices = scenario switch {
            "missing" => [], "duplicate" => [new(1, 5), new(1, 5)], "foreign" => [new(9, 5)],
            "unchanged" => [new(1, 5), new(2, 5)], _ => [new(1, 5), new(3, 5)]
        };
        Assert.Throws<BadRequestException>(() => WeightLossPricing.Apply(rows, prices));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(0.001)]
    [InlineData(10000000000000000)]
    public void Rejects_invalid_money(decimal amount) =>
        Assert.Throws<BadRequestException>(() => WeightLossPricing.Apply([Impact(1)], [new(1, amount)]));

    [Fact]
    public void Rejects_total_overflow_even_when_individual_amounts_fit() =>
        Assert.Throws<BadRequestException>(() => WeightLossPricing.Apply([Impact(1), Impact(2)], [new(1, 9000000000000000), new(2, 9000000000000000)]));
}
