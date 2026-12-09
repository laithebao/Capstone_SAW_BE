using System.Globalization;
using SAW.Domain.Entities;

namespace SAW.Infrastructure.AiForecast;

/// <summary>
/// Một số liệu của lô, đọc từ cơ sở dữ liệu. <see cref="Key"/> ổn định để AI và validator dẫn chiếu.
/// Chỉ là số đo/sự kiện, không chứa nhận xét hay ngưỡng đánh giá.
/// </summary>
public sealed record ForecastFact(string Key, string Label, string Value, string? Unit = null)
{
    public const string MissingValue = "thiếu";

    public bool IsMissing => Value == MissingValue;

    /// <summary>Giá trị kèm đơn vị như hiển thị cho người dùng.</summary>
    public string Display => IsMissing || string.IsNullOrEmpty(Unit) ? Value : $"{Value} {Unit}";
}

/// <summary>Bảng sự kiện của một lô gửi cho AI.</summary>
public sealed record BatchFactSheet(
    long ProductBatchId,
    string BatchCode,
    string ProductName,
    string CropName,
    string? CategoryName,
    IReadOnlyList<ForecastFact> Facts)
{
    public ForecastFact? Find(string key) =>
        Facts.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal));
}

/// <summary>
/// Dựng bảng sự kiện từ snapshot, chỉ gồm: thời gian bảo quản và hạn công bố, dải bảo quản chuẩn,
/// và lịch sử nhiệt độ, độ ẩm (loại nông sản nằm ở tiêu đề lô). Không có QC, vị trí kho, tồn kho, đóng gói.
/// Không có logic chọn lô và không đặt ngưỡng đánh giá: AI là bên nhận định, code chỉ cung cấp số liệu có khóa.
/// </summary>
public static class ForecastFactSheet
{
    public static BatchFactSheet Build(ForecastInputSnapshot snapshot)
    {
        var b = snapshot.Batch;
        var range = StorageRange.For(b);
        var shelfDays = b.ShelfLifeDaysSnapshot ?? b.CropType?.ShelfLifeDays;
        var facts = new List<ForecastFact>
        {
            new("harvestDate", "Ngày thu hoạch", b.HarvestDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            b.ExpiryDate.HasValue
                ? new ForecastFact("expiryDate", "Ngày hết hạn công bố", b.ExpiryDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : Missing("expiryDate", "Ngày hết hạn công bố"),
            new("daysFromHarvest", "Số ngày kể từ thu hoạch", Num(snapshot.DaysFromHarvest), "ngày"),
            snapshot.DaysUntilExpiry.HasValue
                ? new ForecastFact("daysUntilExpiry", "Số ngày còn lại đến hạn công bố (âm là đã quá hạn)", Num(snapshot.DaysUntilExpiry.Value), "ngày")
                : Missing("daysUntilExpiry", "Số ngày còn lại đến hạn công bố (âm là đã quá hạn)"),
            shelfDays.HasValue
                ? new ForecastFact("shelfLifeDays", "Thời hạn lưu kho khuyến nghị", Num(shelfDays.Value), "ngày")
                : Missing("shelfLifeDays", "Thời hạn lưu kho khuyến nghị"),
            snapshot.ShelfLifeConsumedPct.HasValue
                ? new ForecastFact("shelfLifeConsumed", "Tỷ lệ thời hạn lưu kho khuyến nghị đã qua", Num(snapshot.ShelfLifeConsumedPct.Value), "%")
                : Missing("shelfLifeConsumed", "Tỷ lệ thời hạn lưu kho khuyến nghị đã qua"),

            Number("range.tempMin", "Nhiệt độ bảo quản chuẩn, thấp nhất", range.TempMin, "°C"),
            Number("range.tempMax", "Nhiệt độ bảo quản chuẩn, cao nhất", range.TempMax, "°C"),
            Number("range.humMin", "Độ ẩm không khí chuẩn, thấp nhất", range.HumMin, "%"),
            Number("range.humMax", "Độ ẩm không khí chuẩn, cao nhất", range.HumMax, "%"),
        };

        AddEnvironment(facts, snapshot.EnvStats);

        return new BatchFactSheet(b.ProductBatchId, b.BatchCode, b.ProductName,
            b.CropType?.CropName ?? "N/A", b.CropType?.CategoryName, facts);
    }

    private static void AddEnvironment(List<ForecastFact> facts, EnvironmentStats? env)
    {
        facts.Add(new ForecastFact("env.count", "Tổng số lần đo nhiệt độ, độ ẩm đã ghi nhận của lô", Num(env?.LogCount ?? 0), "lần"));
        facts.Add(env is null ? Missing("env.historyDays", "Số ngày lịch sử nhật ký (từ lần đo đầu đến lần đo cuối)")
            : new ForecastFact("env.historyDays", "Số ngày lịch sử nhật ký (từ lần đo đầu đến lần đo cuối)", Num(env.HistoryDays), "ngày"));
        facts.Add(env?.DaysSinceLastLog is { } since
            ? new ForecastFact("env.daysSinceLastLog", "Số ngày kể từ lần đo gần nhất", Num(since), "ngày")
            : Missing("env.daysSinceLastLog", "Số ngày kể từ lần đo gần nhất"));
        facts.Add(Number("env.tempMin", "Nhiệt độ đo thấp nhất", env?.MinTempC, "°C"));
        facts.Add(Number("env.tempAvg", "Nhiệt độ đo trung bình", env?.AvgTempC, "°C"));
        facts.Add(Number("env.tempMax", "Nhiệt độ đo cao nhất", env?.MaxTempC, "°C"));
        facts.Add(Number("env.latestTemp", "Nhiệt độ ở lần đo gần nhất", env?.LatestTempC, "°C"));
        facts.Add(Number("env.humAvg", "Độ ẩm không khí đo trung bình", env?.AvgHumidityPct, "%"));
        facts.Add(Number("env.latestHum", "Độ ẩm không khí ở lần đo gần nhất", env?.LatestHumidityPct, "%"));
        facts.Add(Count("env.tempOutOfRangeCount", "Số lần đo nhiệt độ ngoài dải chuẩn của lô", env?.TempDeviationCount));
        facts.Add(Count("env.humOutOfRangeCount", "Số lần đo độ ẩm ngoài dải chuẩn của lô", env?.HumidityDeviationCount));
    }

    private static ForecastFact Missing(string key, string label) => new(key, label, ForecastFact.MissingValue);

    private static ForecastFact Number(string key, string label, decimal? value, string? unit = null) =>
        value.HasValue ? new ForecastFact(key, label, Num(value.Value), unit) : Missing(key, label);

    private static ForecastFact Count(string key, string label, int? value) =>
        value.HasValue ? new ForecastFact(key, label, Num(value.Value), "lần") : Missing(key, label);

    /// <summary>Định dạng số bất biến theo văn hóa, tối đa hai chữ số thập phân.</summary>
    internal static string Num(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);
}
