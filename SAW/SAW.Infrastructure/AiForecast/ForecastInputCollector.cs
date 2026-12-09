using Microsoft.EntityFrameworkCore;
using SAW.Domain.Entities;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.AiForecast;

/// <summary>
/// Thu thập dữ liệu để AI đánh giá nguy cơ hao hụt của lô. Chỉ gồm:
/// - Loại nông sản và dải nhiệt độ, độ ẩm bảo quản chuẩn (của lô hoặc của loại cây)
/// - Thời gian: ngày thu hoạch, hạn công bố, hạn lưu kho khuyến nghị
/// - Toàn bộ lịch sử nhật ký nhiệt độ, độ ẩm đã ghi nhận của lô (không cắt theo cửa sổ thời gian)
/// Không đọc QC, vị trí kho, tồn kho hay đóng gói: các dữ liệu đó không phải căn cứ của chức năng này.
/// </summary>
public sealed class ForecastInputCollector(AppDbContext db)
{
    /// <summary>Giới hạn an toàn số bản ghi nhật ký đọc cho một lô (lấy các bản ghi mới nhất).</summary>
    internal const int MaxEnvironmentLogs = 20000;

    private const string EligibleStatus = "IN_STOCK";

    /// <summary>Chỉ xét lô đang IN_STOCK và còn tồn kho dương.</summary>
    internal IQueryable<ProductBatch> EligibleBatches =>
        db.ProductBatches
            .AsNoTracking()
            .Where(b => b.BatchStatus == EligibleStatus && b.Inventories.Any(i => i.QuantityOnHand > 0));

    public Task<List<ProductBatch>> ListEligibleBatchesAsync(CancellationToken ct) =>
        EligibleBatches
            .Include(b => b.CropType)
            .Include(b => b.GrowingArea)
            .Include(b => b.Supplier)
            .OrderBy(b => b.BatchCode)
            .ThenBy(b => b.ProductBatchId)
            .ToListAsync(ct);

    public async Task<ForecastInputSnapshot> CollectAsync(ProductBatch batch, CancellationToken ct)
    {
        var productBatchId = batch.ProductBatchId;

        // Toàn bộ lịch sử nhật ký môi trường của lô (mới nhất trước); chỉ đọc 3 cột cần thiết.
        var envLogs = await db.EnvironmentLogs
            .AsNoTracking()
            .Where(e => e.ProductBatchId == productBatchId)
            .OrderByDescending(e => e.RecordedAt)
            .Select(e => new { e.RecordedAt, e.TemperatureC, e.HumidityPct })
            .Take(MaxEnvironmentLogs)
            .ToListAsync(ct);

        // Các chỉ số thời gian
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        var daysFromHarvest = Math.Max(0, today.DayNumber - batch.HarvestDate.DayNumber);
        
        int? daysUntilExpiry = batch.ExpiryDate.HasValue
            ? batch.ExpiryDate.Value.DayNumber - today.DayNumber
            : null;

        decimal? shelfLifeConsumedPct = null;
        var totalShelfLife = batch.ShelfLifeDaysSnapshot ?? batch.CropType?.ShelfLifeDays;
        if (totalShelfLife is > 0)
        {
            shelfLifeConsumedPct = Math.Round((decimal)daysFromHarvest / totalShelfLife.Value * 100m, 1);
        }

        // Thống kê môi trường (Min, Max, Avg, số lần lệch ngưỡng)
        EnvironmentStats? envStats = null;
        if (envLogs.Count > 0)
        {
            var validTemps = envLogs.Select(e => e.TemperatureC).ToList();
            var validHumids = envLogs.Where(e => e.HumidityPct.HasValue).Select(e => e.HumidityPct!.Value).ToList();

            var range = StorageRange.For(batch);

            var latest = envLogs[0];
            var oldest = envLogs[^1];
            var nowUtc = DateTime.UtcNow;

            envStats = new EnvironmentStats(
                AvgTempC: Math.Round(validTemps.Average(), 1),
                MinTempC: validTemps.Min(),
                MaxTempC: validTemps.Max(),
                AvgHumidityPct: validHumids.Count > 0 ? Math.Round(validHumids.Average(), 1) : null,
                TempDeviationCount: range.HasTempRange ? envLogs.Count(e => range.IsTempOutOfRange(e.TemperatureC)) : null,
                LogCount: envLogs.Count,
                HistoryDays: Math.Max(0, (int)(latest.RecordedAt - oldest.RecordedAt).TotalDays),
                HumidityDeviationCount: range.HasHumidityRange && validHumids.Count > 0
                    ? validHumids.Count(range.IsHumidityOutOfRange)
                    : null,
                LatestTempC: latest.TemperatureC,
                LatestHumidityPct: latest.HumidityPct,
                DaysSinceLastLog: Math.Max(0, (int)(nowUtc - latest.RecordedAt).TotalDays)
            );
        }

        return new ForecastInputSnapshot(
            Batch: batch,
            EnvStats: envStats,
            DaysFromHarvest: daysFromHarvest,
            DaysUntilExpiry: daysUntilExpiry,
            ShelfLifeConsumedPct: shelfLifeConsumedPct
        );
    }
}
