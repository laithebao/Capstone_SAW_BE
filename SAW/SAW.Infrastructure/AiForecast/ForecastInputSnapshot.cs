using SAW.Domain.Entities;

namespace SAW.Infrastructure.AiForecast;

/// <summary>Dải nhiệt độ/độ ẩm bảo quản chuẩn của lô: ưu tiên giá trị đặt cho lô, sau đó theo loại cây.</summary>
public sealed record StorageRange(decimal? TempMin, decimal? TempMax, decimal? HumMin, decimal? HumMax)
{
    public static StorageRange For(ProductBatch batch) => new(
        batch.ExpectedMinTempC ?? batch.CropType?.ExpectedMinTempC,
        batch.ExpectedMaxTempC ?? batch.CropType?.ExpectedMaxTempC,
        batch.ExpectedMinHumidityPct ?? batch.CropType?.ExpectedMinHumidityPct,
        batch.ExpectedMaxHumidityPct ?? batch.CropType?.ExpectedMaxHumidityPct);

    public bool HasTempRange => TempMin.HasValue || TempMax.HasValue;
    public bool HasHumidityRange => HumMin.HasValue || HumMax.HasValue;

    public bool IsTempOutOfRange(decimal value) =>
        (TempMin.HasValue && value < TempMin.Value) || (TempMax.HasValue && value > TempMax.Value);

    public bool IsHumidityOutOfRange(decimal value) =>
        (HumMin.HasValue && value < HumMin.Value) || (HumMax.HasValue && value > HumMax.Value);
}

/// <summary>
/// Thống kê toàn bộ lịch sử nhật ký môi trường đã ghi nhận của lô (từ lần đo đầu đến lần đo mới nhất).
/// <see cref="HistoryDays"/> là số ngày giữa lần đo đầu và lần đo cuối.
/// Số lần lệch là null khi lô/loại cây không có dải chuẩn tương ứng (không thể so sánh).
/// </summary>
public sealed record EnvironmentStats(
    decimal AvgTempC,
    decimal MinTempC,
    decimal MaxTempC,
    decimal? AvgHumidityPct,
    int? TempDeviationCount,
    int LogCount,
    int HistoryDays,
    int? HumidityDeviationCount = null,
    decimal? LatestTempC = null,
    decimal? LatestHumidityPct = null,
    int? DaysSinceLastLog = null
);

/// <summary>
/// Dữ liệu AI được phép xét cho một lô: loại nông sản (qua <see cref="Batch"/>), thời gian bảo quản và hạn công bố,
/// và lịch sử nhật ký nhiệt độ, độ ẩm. Không có QC, vị trí kho, tồn kho hay đóng gói.
/// </summary>
public sealed record ForecastInputSnapshot(
    ProductBatch Batch,
    EnvironmentStats? EnvStats,
    int DaysFromHarvest,
    int? DaysUntilExpiry,
    decimal? ShelfLifeConsumedPct
);
