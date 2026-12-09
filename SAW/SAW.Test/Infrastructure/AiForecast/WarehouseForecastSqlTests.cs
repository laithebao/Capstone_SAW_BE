using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SAW.Application.Features.SpoilageForecast;
using SAW.Domain.Entities;
using SAW.Infrastructure.AiForecast;
using SAW.Infrastructure.Persistence;
using SAW.Test.Infrastructure.ProductBatches;
using Xunit;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class WarehouseForecastSqlTests(ReceivingSqlFixture fixture) : IClassFixture<ReceivingSqlFixture>
{
    internal static SpoilageForecastService CreateService(AppDbContext db, IForecastModelClient model)
    {
        var options = new SpoilageRagOptions();
        return new SpoilageForecastService(db, model, new ForecastInputCollector(db),
            new ForecastRetrievalPlanner(new StubKnowledgeRetriever(), options), options,
            NullLogger<SpoilageForecastService>.Instance);
    }

    [ReceivingSqlFact]
    public async Task GenerateForecasts_ExaminesOnlyInStockBatchesAndReadsOnlyLatestResults()
    {
        var first = await fixture.BatchAsync();
        var second = await fixture.BatchAsync();
        var empty = await fixture.BatchAsync();
        var pending = await fixture.BatchAsync();
        var partial = await fixture.BatchAsync();
        await using var db = fixture.Context();
        await StockAsync(db, first, "IN_STOCK");
        await StockAsync(db, second, "IN_STOCK");
        await StockAsync(db, empty, "IN_STOCK", quantity: 0);
        await StockAsync(db, partial, "PARTIALLY_ISSUED");

        // Phản hồi AI giả nêu "đã qua 3 ngày kể từ thu hoạch" và "còn 7 ngày đến hạn"; bộ kiểm tra chỉ giữ kết luận khi số liệu
        // khớp dữ liệu thật, nên lô phải có đúng các mốc đó (tính theo giờ Việt Nam như ForecastInputCollector).
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        var harvest = today.AddDays(-3);
        var expiry = today.AddDays(7);
        await db.ProductBatches.Where(b => b.ProductBatchId == first.ProductBatchId || b.ProductBatchId == second.ProductBatchId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(b => b.HarvestDate, harvest)
                .SetProperty(b => b.ExpiryDate, expiry));

        db.AiRiskForecasts.AddRange(new[] { first, empty, pending }.Select(batch => new AiRiskForecast
        {
            ProductBatchId = batch.ProductBatchId,
            SpoilageRiskScore = 95m,
            RiskLevel = "CRITICAL",
            GeneratedAt = DateTime.UtcNow.AddMinutes(-1),
            ModelVersion = "old-model"
        }));
        await db.SaveChangesAsync();

        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, prompt, _) =>
            {
                prompt.Should().Contain(first.BatchCode).And.Contain(second.BatchCode);
                prompt.Should().NotContain(empty.BatchCode).And.NotContain(pending.BatchCode).And.NotContain(partial.BatchCode);
            })
            .ReturnsAsync((SpoilageForecastServiceTests.ModelResponse([second, first], first.ProductBatchId), "test-model"));

        var service = CreateService(db, model.Object);
        var (result, error) = await service.GenerateForecastsAsync();

        error.Should().BeNull();
        result!.Batches.Select(f => f.ProductBatchId).Should().BeEquivalentTo([first.ProductBatchId, second.ProductBatchId]);
        result.Batches.Select(f => f.BatchCode).Should().BeInAscendingOrder(StringComparer.Ordinal);
        result.Batches.Single(f => f.ProductBatchId == first.ProductBatchId).AtRisk.Should().BeTrue();
        result.Batches.Single(f => f.ProductBatchId == second.ProductBatchId).Status.Should().Be(SpoilageAssessmentStatus.NotAtRisk);
        model.Verify(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var readDb = fixture.Context();
        var saved = await readDb.AiRiskForecasts.Where(f => f.ModelVersion == "test-model")
            .OrderBy(f => f.ProductBatchId).ToListAsync();
        saved.Select(f => f.ProductBatchId).Should().Equal(first.ProductBatchId, second.ProductBatchId);
        saved.Should().OnlyContain(f => f.RiskLevel == "NOT_RATED" && f.SpoilageRiskScore == null
            && f.PredictedLossPercent == null && f.SafeStorageRemainingDays == null);
        result.Batches.Should().OnlyContain(f => !f.IsFromCache && f.GeneratedAt.Offset == TimeSpan.FromHours(7));
        var latest = await service.GetLatestForecastsAsync();
        latest.EligibleBatchCount.Should().Be(2);
        latest.Batches.Select(f => f.ProductBatchId).Should().BeEquivalentTo([first.ProductBatchId, second.ProductBatchId]);
        latest.Batches.Should().OnlyContain(f => f.IsFromCache);
        (await service.GetForecastHistoryAsync(first.ProductBatchId)).Select(f => f.ModelVersion)
            .Should().Equal("test-model", "old-model");

        await db.Inventories.Where(i => i.ProductBatchId == second.ProductBatchId)
            .ExecuteUpdateAsync(update => update.SetProperty(i => i.QuantityOnHand, 0m));
        (await service.GetLatestForecastsAsync()).Batches.Should().ContainSingle()
            .Which.ProductBatchId.Should().Be(first.ProductBatchId);
    }

    internal static async Task StockAsync(AppDbContext db, ProductBatch batch, string status, decimal quantity = 100)
    {
        await db.ProductBatches.Where(b => b.ProductBatchId == batch.ProductBatchId)
            .ExecuteUpdateAsync(update => update.SetProperty(b => b.BatchStatus, status));
        var location = new WarehouseLocation
        {
            LocationCode = "FC-" + Guid.NewGuid().ToString("N")[..12],
            ZoneName = "Forecast test"
        };
        db.WarehouseLocations.Add(location);
        await db.SaveChangesAsync();

        // The fixture creates AvailableQuantity as a regular column.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO INVENTORY (ProductBatchID, WarehouseLocationID, QuantityOnHand, ReservedQuantity, AvailableQuantity, Unit)
            VALUES ({batch.ProductBatchId}, {location.WarehouseLocationId}, {quantity}, 0, {quantity}, 'kg')
            """);
    }
}

public sealed class WarehouseForecastEligibilitySqlTests(ReceivingSqlFixture fixture) : IClassFixture<ReceivingSqlFixture>
{
    [ReceivingSqlFact]
    public async Task GenerateForecasts_WithoutEligibleBatches_DoesNotCallModelOrWrite()
    {
        var pending = await fixture.BatchAsync();
        await using var db = fixture.Context();
        await WarehouseForecastSqlTests.StockAsync(db, pending, "PENDING_QC");
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        var service = WarehouseForecastSqlTests.CreateService(db, model.Object);

        var (result, error) = await service.GenerateForecastsAsync();

        error.Should().BeNull();
        result!.Batches.Should().BeEmpty();
        model.VerifyNoOtherCalls();
        (await db.AiRiskForecasts.AnyAsync(f => f.ProductBatchId == pending.ProductBatchId)).Should().BeFalse();
    }
}

public sealed class WarehouseForecastAtomicitySqlTests(ReceivingSqlFixture fixture) : IClassFixture<ReceivingSqlFixture>
{
    [ReceivingSqlFact]
    public async Task GenerateForecasts_WhenNoLotCanBeAssessedSavesNothing()
    {
        await using var db = fixture.Context();
        var batches = new List<ProductBatch>();
        for (var index = 0; index < 5; index++)
        {
            var batch = await fixture.BatchAsync();
            await WarehouseForecastSqlTests.StockAsync(db, batch, "IN_STOCK");
            batches.Add(batch);
        }

        var previous = new AiRiskForecast
        {
            ProductBatchId = batches[0].ProductBatchId, RiskLevel = "HIGH", ModelVersion = "previous-model"
        };
        db.AiRiskForecasts.Add(previous);
        await db.SaveChangesAsync();

        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("{\"assessments\":[]}", "test-model"));

        var service = WarehouseForecastSqlTests.CreateService(db, model.Object);
        var (result, error) = await service.GenerateForecastsAsync();

        result.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
        model.Verify(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtLeast(2));
        await using var readDb = fixture.Context();
        (await readDb.AiRiskForecasts.Select(f => f.AiRiskForecastId).ToListAsync())
            .Should().Equal(previous.AiRiskForecastId);
    }
}
