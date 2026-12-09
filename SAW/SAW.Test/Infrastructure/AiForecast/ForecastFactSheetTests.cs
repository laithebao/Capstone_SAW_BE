using FluentAssertions;
using SAW.Domain.Entities;
using SAW.Infrastructure.AiForecast;
using Xunit;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class ForecastFactSheetTests
{
    internal static ForecastInputSnapshot Snapshot(
        ProductBatch? batch = null, EnvironmentStats? env = null, int? daysUntilExpiry = 7)
    {
        batch ??= new ProductBatch
        {
            ProductBatchId = 42, BatchCode = "LH-20261028-01", ProductName = "Khoai tây hồng",
            CropType = new CropType
            {
                CropName = "Khoai tây Đà Lạt", CategoryName = "Củ quả", ShelfLifeDays = 30,
                ExpectedMinTempC = 4m, ExpectedMaxTempC = 8m, ExpectedMinHumidityPct = 85m, ExpectedMaxHumidityPct = 90m
            },
            HarvestDate = new DateOnly(2026, 10, 20), ExpiryDate = new DateOnly(2026, 11, 20),
            BatchStatus = "IN_STOCK", QualityGrade = "A"
        };
        return new ForecastInputSnapshot(batch, env, 8, daysUntilExpiry, 26.7m);
    }

    private static string Value(BatchFactSheet sheet, string key) => sheet.Find(key)!.Value;

    [Fact]
    public void Build_UsesStableFactKeysWithValuesAndUnits()
    {
        var env = new EnvironmentStats(6.2m, 4.5m, 9.1m, 87m, TempDeviationCount: 3, LogCount: 72, HistoryDays: 45, HumidityDeviationCount: 0,
            LatestTempC: 5.5m, LatestHumidityPct: 88m, DaysSinceLastLog: 0);

        var sheet = ForecastFactSheet.Build(Snapshot(env: env));

        sheet.ProductBatchId.Should().Be(42);
        sheet.CropName.Should().Be("Khoai tây Đà Lạt");
        Value(sheet, "daysFromHarvest").Should().Be("8");
        Value(sheet, "daysUntilExpiry").Should().Be("7");
        Value(sheet, "shelfLifeConsumed").Should().Be("26.7");
        Value(sheet, "env.count").Should().Be("72");
        Value(sheet, "env.historyDays").Should().Be("45");
        Value(sheet, "env.daysSinceLastLog").Should().Be("0");
        Value(sheet, "env.latestTemp").Should().Be("5.5");
        Value(sheet, "env.latestHum").Should().Be("88");
        sheet.Find("env.periodHours").Should().BeNull();
        Value(sheet, "env.tempMax").Should().Be("9.1");
        Value(sheet, "env.tempOutOfRangeCount").Should().Be("3");
        Value(sheet, "env.humOutOfRangeCount").Should().Be("0");
        sheet.Find("env.tempMax")!.Display.Should().Be("9.1 °C");
        sheet.Facts.Select(f => f.Key).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Build_RangePrefersBatchValuesOverCropValues()
    {
        var snapshot = Snapshot();
        snapshot.Batch.ExpectedMinTempC = 2m;
        snapshot.Batch.ExpectedMaxHumidityPct = 95m;

        var sheet = ForecastFactSheet.Build(snapshot);

        Value(sheet, "range.tempMin").Should().Be("2");
        Value(sheet, "range.tempMax").Should().Be("8");
        Value(sheet, "range.humMax").Should().Be("95");
    }

    [Fact]
    public void Build_MarksUnavailableDataAsMissingInsteadOfGuessing()
    {
        var snapshot = Snapshot(daysUntilExpiry: null);
        snapshot.Batch.ExpiryDate = null;

        var sheet = ForecastFactSheet.Build(snapshot);

        foreach (var key in new[] { "expiryDate", "daysUntilExpiry", "env.tempAvg",
                     "env.humAvg", "env.tempOutOfRangeCount", "env.humOutOfRangeCount",
                     "env.historyDays", "env.daysSinceLastLog", "env.latestTemp", "env.latestHum" })
            sheet.Find(key)!.IsMissing.Should().BeTrue(key);

        Value(sheet, "env.count").Should().Be("0");
    }

    [Fact]
    public void Build_ContainsOnlyTimeRangeAndEnvironmentFacts_NoQcLocationQuantityOrPackaging()
    {
        var snapshot = Snapshot(env: new EnvironmentStats(6.2m, 4.5m, 9.1m, 87m, 3, 72, 72, 0));
        snapshot.Batch.PackagingType = "Thùng carton";
        snapshot.Batch.VerifiedPackagingType = "Bao tải";
        snapshot.Batch.QualityGrade = "A";

        var sheet = ForecastFactSheet.Build(snapshot);

        sheet.Facts.Select(f => f.Key).Should().OnlyContain(key =>
            key == "harvestDate" || key == "expiryDate" || key == "daysFromHarvest" || key == "daysUntilExpiry"
            || key == "shelfLifeDays" || key == "shelfLifeConsumed"
            || key.StartsWith("range.", StringComparison.Ordinal) || key.StartsWith("env.", StringComparison.Ordinal));
        sheet.Facts.Should().NotContain(f => f.Value.Contains("carton") || f.Value.Contains("Bao tải"));
        sheet.CropName.Should().Be("Khoai tây Đà Lạt");
    }

    [Fact]
    public void StorageRange_NoRange_CannotJudgeOutOfRange()
    {
        var range = StorageRange.For(new ProductBatch());

        range.HasTempRange.Should().BeFalse();
        range.HasHumidityRange.Should().BeFalse();
        range.IsTempOutOfRange(99m).Should().BeFalse();
        range.IsHumidityOutOfRange(1m).Should().BeFalse();
    }
}
