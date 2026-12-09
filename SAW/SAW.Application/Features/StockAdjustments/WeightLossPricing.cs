using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;

namespace SAW.Application.Features.StockAdjustments;

public static class WeightLossPricing
{
    public static bool ValidAmount(decimal amount) => amount > 0
        && amount <= WeightPurchasePolicy.MaximumMoney && decimal.Round(amount, 2) == amount;

    public static List<WeightLossImpact> Apply(IReadOnlyList<WeightLossImpact> impacts, IReadOnlyList<AdjustmentLinePrice> prices)
    {
        var required = impacts.Where(i => i.Action == "PROPOSE").Select(i => i.LineId).Order().ToArray();
        if (prices == null || prices.Count > 100 || prices.Any(p => p == null || !ValidAmount(p.LineTotal))
            || !required.SequenceEqual(prices.Select(p => p.LineId).Order()))
            throw new BadRequestException("Nhập thành tiền mới cho từng dòng cần gửi đề xuất; không nhập giá cho dòng giữ nguyên hoặc bị hủy.");
        var amounts = prices.ToDictionary(p => p.LineId, p => p.LineTotal);
        var result = impacts.Select(i => i with {
            ProposedLineTotal = amounts.GetValueOrDefault(i.LineId, i.ProposedLineTotal),
            RequiresManagerPrice = false,
            ProposedOrderTotal = i.ProposedOrderTotal + impacts.Where(other => other.OrderId == i.OrderId)
                .Sum(other => amounts.GetValueOrDefault(other.LineId, other.ProposedLineTotal) - other.ProposedLineTotal)
        }).ToList();
        if (result.Any(i => i.ProposedOrderTotal < 0 || i.ProposedOrderTotal > WeightPurchasePolicy.MaximumMoney))
            throw new BadRequestException("Tổng giá trị đơn sau điều chỉnh vượt giới hạn lưu trữ.");
        return result;
    }
}
