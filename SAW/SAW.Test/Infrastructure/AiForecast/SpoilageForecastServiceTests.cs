using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SAW.Application.Features.SpoilageForecast;
using SAW.Domain.Entities;
using SAW.Infrastructure.AiChat.Rag;
using SAW.Infrastructure.AiForecast;
using SAW.Infrastructure.Persistence;

namespace SAW.Test.Infrastructure.AiForecast;

internal sealed class StubKnowledgeRetriever(KnowledgeRetrievalStatus status = KnowledgeRetrievalStatus.Ok) : IKnowledgeRetriever
{
    public const string ChunkId = "knowledge/postharvest-causes.md#0";
    public int CallCount { get; private set; }

    public Task<IReadOnlyList<KnowledgeRetrieval>> RetrieveManyAsync(
        IReadOnlyList<string> queries, string? docType, int topK, float minScore, CancellationToken ct = default)
    {
        CallCount++;
        var result = status switch
        {
            KnowledgeRetrievalStatus.Ok => new KnowledgeRetrieval(status,
                [new KnowledgeHit(ChunkId, "knowledge/postharvest-causes.md", "Nguyên nhân hao hụt", 0, 0.7f, "Hô hấp tăng khi bảo quản lâu sau thu hoạch.")]),
            _ => new KnowledgeRetrieval(status, [])
        };
        return Task.FromResult<IReadOnlyList<KnowledgeRetrieval>>(queries.Select(_ => result).ToArray());
    }

    public Task<string?> GetActiveCollectionNameAsync(CancellationToken ct = default) =>
        Task.FromResult<string?>("saw-kb-test-version");
}

public sealed class SpoilageForecastServiceTests
{
    private static AppDbContext Database() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static SpoilageForecastService Service(AppDbContext db, Mock<IForecastModelClient> model, IKnowledgeRetriever? retriever = null)
    {
        var options = new SpoilageRagOptions();
        return new(db, model.Object, new ForecastInputCollector(db),
            new ForecastRetrievalPlanner(retriever ?? new StubKnowledgeRetriever(), options), options,
            NullLogger<SpoilageForecastService>.Instance);
    }

    private static async Task<ProductBatch[]> SeedAsync(AppDbContext db, int count = 1)
    {
        var crop = new CropType { CropCode = "CROP", CropName = "Mango", CategoryName = "Fruit", ShelfLifeDays = 10 };
        var area = new GrowingArea { AreaName = "Area", Province = "Province", District = "District", Ward = "Ward", Region = "South" };
        var supplier = new Supplier { SupplierCode = "SUP", SupplierName = "Supplier", TaxCode = "0123456789", ContactPerson = "Contact", Address = "Address" };
        var location = new WarehouseLocation { LocationCode = "A1", ZoneName = "Zone" };
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        var batches = Enumerable.Range(1, count).Select(id => new ProductBatch { ProductBatchId = id, BatchCode = $"B-{id:00}", ProductName = "Mango",
            CropType = crop, GrowingArea = area, Supplier = supplier, Unit = "kg", BatchStatus = "IN_STOCK", HarvestDate = today.AddDays(-3),
            ExpiryDate = today.AddDays(7), Inventories = [new Inventory { WarehouseLocation = location, QuantityOnHand = 100 }] }).ToArray();
        db.AddRange(batches); await db.SaveChangesAsync(); return batches;
    }

    /// <summary>Phản hồi hợp lệ của AI: lô trong <paramref name="atRiskIds"/> có nguy cơ, các lô còn lại thì không.</summary>
    internal static string ModelResponse(IEnumerable<ProductBatch> batches, params long[] atRiskIds) =>
        JsonSerializer.Serialize(new
        {
            assessments = batches.Select(b => atRiskIds.Contains(b.ProductBatchId)
                ? (object)new
                {
                    productBatchId = b.ProductBatchId, atRisk = true,
                    causes = new[] { new { text = "Lô đang IN_STOCK và đã qua 3 ngày kể từ thu hoạch, hô hấp tăng theo thời gian.",
                        evidence = new[] { new { factKey = "daysFromHarvest", value = "3" } },
                        citations = new[] { StubKnowledgeRetriever.ChunkId } } },
                    actions = new[] { new { text = "Kiểm tra thiết bị làm mát của khu vực lưu kho.", causeIndex = 0,
                        actionCode = "CHECK_STORAGE_AREA", reason = "Lô đã qua 3 ngày kể từ thu hoạch." } },
                    dataGaps = Array.Empty<string>(), notAtRiskReason = (string?)null,
                    notAtRiskEvidence = Array.Empty<object>()
                }
                : new
                {
                    productBatchId = b.ProductBatchId, atRisk = false,
                    causes = Array.Empty<object>(), actions = Array.Empty<object>(), dataGaps = Array.Empty<string>(),
                    notAtRiskReason = (string?)"Lô đang IN_STOCK, còn 7 ngày đến hạn công bố.",
                    notAtRiskEvidence = new[] { new { factKey = "daysUntilExpiry", value = "7" } }
                })
        });

    private static AiRiskForecast Stored(ProductBatch batch, long id, DateTime at, string? json, string model = "m") => new()
    { ProductBatch = batch, AiRiskForecastId = id, RiskLevel = "NOT_RATED", GeneratedAt = at,
        Recommendation = "Stored", ModelVersion = $"{model}-{id}", InputSnapshotJson = json };

    private static string StoredJson(string status = "AtRisk", string method = "AI_RAG_V1") => JsonSerializer.Serialize(new
    {
        method, status,
        sources = new[] { new { chunkId = "k#1", title = "Tài liệu", sourceFile = "knowledge/k.md", chunkIndex = 1, score = 0.7, content = "Nội dung đoạn trích" } },
        result = new
        {
            causes = new[] { new { text = "Nguyên nhân A", evidence = new[] { new { factKey = "daysFromHarvest", label = "Số ngày", value = "3", unit = "ngày" } },
                citationChunkIds = new[] { "k#1", "k#bị-mất" } } },
            actions = new[] { new { text = "Việc A", causeIndex = 0, ownerRole = "QC_STAFF", reason = "Vì A" } },
            dataGaps = new[] { new { factKey = "env.humAvg", label = "Độ ẩm" } },
            notAtRiskReason = (string?)null
        }
    });

    [Theory]
    [InlineData("PENDING_QC", 100)]
    [InlineData("DISPOSED", 100)]
    [InlineData("RECEIVED", 100)]
    [InlineData("RESERVED", 100)]
    [InlineData("PARTIALLY_ISSUED", 100)]
    [InlineData("IN_STOCK", 0)]
    public async Task OnlyInStockBatchesWithStockAreExaminedAndNothingElseCallsModelOrRetrieval(string status, int stock)
    {
        await using var db = Database(); var batch = (await SeedAsync(db))[0];
        batch.BatchStatus = status; batch.Inventories.Single().QuantityOnHand = stock; await db.SaveChangesAsync();
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict); var retriever = new StubKnowledgeRetriever();
        var (result, error) = await Service(db, model, retriever).GenerateForecastsAsync();
        Assert.Null(error); Assert.Equal(0, result!.EligibleBatchCount); Assert.Empty(result.Batches);
        Assert.Empty(await db.AiRiskForecasts.ToListAsync()); Assert.Equal(0, retriever.CallCount); model.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EveryExaminedLotIsStoredIncludingNotAtRiskWithFactSheetSourcesAndRawOutput()
    {
        await using var db = Database(); var batches = await SeedAsync(db, 5);
        var prompts = new List<string>();
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string prompt, CancellationToken _) =>
            {
                prompts.Add(prompt);
                return Task.FromResult((prompt.Contains("B-05") ? ModelResponse(batches.Skip(4), 5) : ModelResponse(batches.Take(4), 1, 3), "model-x"));
            });
        var service = Service(db, model);

        var (result, error) = await service.GenerateForecastsAsync();

        Assert.Null(error); model.Verify(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal(5, result!.EligibleBatchCount); Assert.Equal(5, result.AssessedBatchCount); Assert.Equal(0, result.UnassessedBatchCount);
        Assert.Equal(new[] { "B-01", "B-02", "B-03", "B-04", "B-05" }, result.Batches.Select(b => b.BatchCode));
        Assert.Equal(new[] { true, false, true, false, true }, result.Batches.Select(b => b.AtRisk));
        Assert.All(result.Batches, b => { Assert.False(b.IsFromCache); Assert.Equal(TimeSpan.FromHours(7), b.GeneratedAt.Offset); Assert.Equal("model-x", b.ModelVersion); });
        var risky = result.Batches[0];
        var cause = Assert.Single(risky.Causes);
        Assert.Equal("daysFromHarvest", Assert.Single(cause.Evidence).FactKey);
        Assert.Equal(StubKnowledgeRetriever.ChunkId, Assert.Single(cause.Sources).ChunkId);
        Assert.Equal(0, Assert.Single(risky.Actions).CauseIndex);
        Assert.Equal(SpoilageAssessmentStatus.NotAtRisk, result.Batches[1].Status);
        Assert.Contains("7 ngày", result.Batches[1].NotAtRiskReason);

        var saved = await db.AiRiskForecasts.AsNoTracking().OrderBy(f => f.ProductBatchId).ToListAsync();
        Assert.Equal(5, saved.Count);
        Assert.All(saved, f => { Assert.Equal("NOT_RATED", f.RiskLevel); Assert.Null(f.SpoilageRiskScore); Assert.Null(f.PredictedLossPercent); Assert.Null(f.SafeStorageRemainingDays); Assert.Null(f.ForecastHorizonDays); });
        using var snapshot = JsonDocument.Parse(saved[0].InputSnapshotJson!);
        var root = snapshot.RootElement;
        Assert.Equal("AI_RAG_V1", root.GetProperty("method").GetString());
        Assert.Equal(ForecastPromptBuilder.PromptVersion, root.GetProperty("promptVersion").GetString());
        Assert.Contains(root.GetProperty("factSheet").EnumerateArray(), f => f.GetProperty("key").GetString() == "daysFromHarvest" && f.GetProperty("value").GetString() == "3");
        Assert.Equal("saw-kb-test-version", root.GetProperty("retrieval").GetProperty("collection").GetString());
        Assert.NotEmpty(root.GetProperty("retrieval").GetProperty("chunks").EnumerateArray());
        Assert.Equal(StubKnowledgeRetriever.ChunkId, root.GetProperty("sources")[0].GetProperty("chunkId").GetString());
        Assert.Contains("productBatchId", root.GetProperty("rawAssessment").GetString());
        Assert.Contains("Hô hấp tăng", prompts[0]); Assert.Contains("[daysFromHarvest]", prompts[0]);
        Assert.DoesNotContain("B-05", prompts[0]); Assert.Contains("B-05", prompts[1]);

        var reread = await service.GetLatestForecastsAsync();
        Assert.Equal(5, reread.AssessedBatchCount); Assert.All(reread.Batches, b => Assert.True(b.IsFromCache));
        Assert.Equal(result.Batches.Select(b => (b.ProductBatchId, b.Status)), reread.Batches.Select(b => (b.ProductBatchId, b.Status)));
        var rereadCause = Assert.Single(reread.Batches[0].Causes);
        Assert.Equal(StubKnowledgeRetriever.ChunkId, Assert.Single(rereadCause.Sources).ChunkId);
    }

    [Fact]
    public async Task InvalidLaterRequestOnlyMarksItsOwnLotsUnassessedWhileEarlierLotsAreSaved()
    {
        await using var db = Database(); var batches = await SeedAsync(db, 5);
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.SetupSequence(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModelResponse(batches.Take(4), 1), "model-x"))
            .ReturnsAsync(("{\"assessments\":[]}", "model-x"))
            .ReturnsAsync(("{\"assessments\":[]}", "model-x"));

        var (result, error) = await Service(db, model).GenerateForecastsAsync();

        Assert.Null(error); Assert.Equal(5, result!.EligibleBatchCount); Assert.Equal(4, result.AssessedBatchCount); Assert.Equal(1, result.UnassessedBatchCount);
        Assert.Equal(SpoilageAssessmentStatus.Unassessed, result.Batches.Single(b => b.ProductBatchId == 5).Status);
        Assert.Equal(5, await db.AiRiskForecasts.CountAsync());
        var reread = await Service(db, model).GetLatestForecastsAsync();
        Assert.Equal(4, reread.AssessedBatchCount); Assert.Equal(1, reread.UnassessedBatchCount);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("timeout")]
    [InlineData("json")]
    [InlineData("invalid")]
    public async Task WhenNoLotCouldBeAssessedReturnsUserFacingErrorAndWritesNothing(string failure)
    {
        await using var db = Database(); await SeedAsync(db);
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        if (failure == "invalid") model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(("không phải json", "m"));
        else
        {
            Exception exception = failure switch { "http" => new HttpRequestException("private provider details"), "timeout" => new OperationCanceledException(), _ => new JsonException("private provider details") };
            model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(exception);
        }

        var (result, error) = await Service(db, model).GenerateForecastsAsync();

        Assert.Null(result); Assert.False(string.IsNullOrWhiteSpace(error)); Assert.DoesNotContain("private provider details", error);
        Assert.Empty(await db.AiRiskForecasts.ToListAsync());
    }

    [Fact]
    public async Task CallerCancellationPropagatesInsteadOfBecomingProviderTimeoutMessage()
    {
        await using var db = Database(); await SeedAsync(db); using var cancellation = new CancellationTokenSource();
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), cancellation.Token))
            .Returns(() => { cancellation.Cancel(); return Task.FromCanceled<(string, string)>(cancellation.Token); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(db, model).GenerateForecastsAsync(cancellation.Token));
        Assert.Empty(await db.AiRiskForecasts.ToListAsync());
    }

    [Theory]
    [InlineData(KnowledgeRetrievalStatus.NoRelevantDocs)]
    [InlineData(KnowledgeRetrievalStatus.Unavailable)]
    public async Task WithoutReferenceDocumentsAiIsToldSoAndCauseNeedsOnlyDatabaseEvidence(KnowledgeRetrievalStatus status)
    {
        await using var db = Database(); await SeedAsync(db);
        string? prompt = null;
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.Setup(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string input, CancellationToken _) =>
            {
                prompt = input;
                var json = JsonSerializer.Serialize(new { assessments = new[] { new { productBatchId = 1, atRisk = true,
                    causes = new[] { new { text = "Lô IN_STOCK đã qua 3 ngày kể từ thu hoạch.", evidence = new[] { new { factKey = "daysFromHarvest", value = "3" } }, citations = Array.Empty<string>() } },
                    actions = Array.Empty<object>(), dataGaps = Array.Empty<string>(), notAtRiskReason = (string?)null, notAtRiskEvidence = Array.Empty<object>() } } });
                return Task.FromResult((json, "m"));
            });

        var (result, error) = await Service(db, model, new StubKnowledgeRetriever(status)).GenerateForecastsAsync();

        Assert.Null(error); Assert.Contains("Không có tài liệu tham chiếu phù hợp", prompt);
        var batch = Assert.Single(result!.Batches); Assert.True(batch.AtRisk); Assert.Empty(Assert.Single(batch.Causes).Sources);
    }

    [Fact]
    public async Task LatestListUsesNewestRowPerEligibleLotAndIgnoresLegacyRowsAndLotsNoLongerEligible()
    {
        await using var db = Database(); var batches = await SeedAsync(db, 5); var at = new DateTime(2026, 11, 1, 5, 0, 0);
        db.AddRange(Stored(batches[0], 1, at.AddMinutes(-1), StoredJson("NotAtRisk")), Stored(batches[0], 2, at, StoredJson("AtRisk")),
            Stored(batches[1], 3, at, StoredJson("NotAtRisk")), Stored(batches[2], 4, at, "{\"legacy\":true}"),
            Stored(batches[3], 5, at, StoredJson()), Stored(batches[4], 6, at, StoredJson()));
        batches[3].Inventories.Single().QuantityOnHand = 0; batches[4].BatchStatus = "DISPOSED"; await db.SaveChangesAsync();
        var service = Service(db, new Mock<IForecastModelClient>(MockBehavior.Strict));

        var latest = await service.GetLatestForecastsAsync();

        Assert.Equal(new long[] { 1, 2 }, latest.Batches.Select(f => f.ProductBatchId));
        Assert.Equal(SpoilageAssessmentStatus.AtRisk, latest.Batches[0].Status);
        Assert.Equal(3, latest.EligibleBatchCount); Assert.Equal(2, latest.AssessedBatchCount); Assert.Equal(1, latest.UnassessedBatchCount);
        Assert.Equal(at.AddHours(7), latest.GeneratedAt!.Value.DateTime); Assert.Equal(TimeSpan.FromHours(7), latest.GeneratedAt.Value.Offset);
        // Tra cứu trực tiếp từng lô vẫn dùng được sau khi lô rời danh sách đủ điều kiện.
        Assert.NotNull(await service.GetLatestForecastAsync(4)); Assert.Null(await service.GetLatestForecastAsync(999));
        Assert.Equal(SpoilageAssessmentStatus.Legacy, (await service.GetLatestForecastAsync(3))!.Status);
    }

    [Fact]
    public async Task StoredAssessmentIsRebuiltWithEvidenceSourcesAndOnlyCitationsThatStillHaveText()
    {
        await using var db = Database(); var batch = (await SeedAsync(db))[0];
        db.Add(Stored(batch, 1, DateTime.UtcNow, StoredJson())); await db.SaveChangesAsync();

        var result = (await Service(db, new Mock<IForecastModelClient>(MockBehavior.Strict)).GetLatestForecastAsync(1))!;

        Assert.True(result.AtRisk); var cause = Assert.Single(result.Causes);
        Assert.Equal("Nguyên nhân A", cause.Text); Assert.Equal("3", Assert.Single(cause.Evidence).Value);
        var source = Assert.Single(cause.Sources); Assert.Equal("k#1", source.ChunkId); Assert.Equal("Nội dung đoạn trích", source.Excerpt);
        var action = Assert.Single(result.Actions); Assert.Equal("QC_STAFF", action.OwnerRole); Assert.Equal(0, action.CauseIndex);
        Assert.Equal("env.humAvg", Assert.Single(result.DataGaps).FactKey);
    }

    [Fact]
    public async Task HistoryBreaksTimestampTiesByIdAndCapsResultsAtTwenty()
    {
        await using var db = Database(); var batch = (await SeedAsync(db))[0]; var at = DateTime.UtcNow;
        db.AddRange(Enumerable.Range(1, 25).Select(id => Stored(batch, id, at, StoredJson("NotAtRisk")))); await db.SaveChangesAsync();
        var service = Service(db, new Mock<IForecastModelClient>(MockBehavior.Strict));
        Assert.Equal("m-25", (await service.GetLatestForecastAsync(1))!.ModelVersion);
        var history = await service.GetForecastHistoryAsync(1, 100);
        Assert.Equal(Enumerable.Range(6, 20).Reverse().Select(id => $"m-{id}"), history.Select(f => f.ModelVersion));
        Assert.All(history, f => Assert.False(f.IsFromCache)); Assert.Equal(5, (await service.GetForecastHistoryAsync(1)).Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid json")]
    [InlineData("{}")]
    public async Task LegacyOrMalformedSnapshotIsReportedAsLegacyWithoutAssessmentContent(string? json)
    {
        await using var db = Database(); var batch = (await SeedAsync(db))[0]; db.Add(Stored(batch, 1, DateTime.UtcNow, json)); await db.SaveChangesAsync();
        var result = (await Service(db, new Mock<IForecastModelClient>(MockBehavior.Strict)).GetLatestForecastAsync(1))!;
        Assert.Equal(SpoilageAssessmentStatus.Legacy, result.Status); Assert.False(result.AtRisk); Assert.Empty(result.Causes); Assert.Empty(result.Actions);
    }

    [Fact]
    public async Task CollectorReadsWholeEnvironmentHistoryNotJustRecentHours()
    {
        await using var db = Database(); var batch = (await SeedAsync(db))[0]; batch.ExpectedMinTempC = 5; batch.ExpectedMaxTempC = 10;
        batch.ExpectedMinHumidityPct = 70; batch.ExpectedMaxHumidityPct = 90; batch.ShelfLifeDaysSnapshot = 20;
        var now = DateTime.UtcNow;
        db.AddRange(new EnvironmentLog { ProductBatch = batch, RecordedAt = now.AddHours(-1), TemperatureC = 4, HumidityPct = 60 },
            new EnvironmentLog { ProductBatch = batch, RecordedAt = now.AddHours(-2), TemperatureC = 10 },
            new EnvironmentLog { ProductBatch = batch, RecordedAt = now.AddHours(-3), TemperatureC = 8, HumidityPct = 95 },
            new EnvironmentLog { ProductBatch = batch, RecordedAt = now.AddDays(-30), TemperatureC = 6, HumidityPct = 80 });
        await db.SaveChangesAsync();
        var snapshot = await new ForecastInputCollector(db).CollectAsync(batch, default);
        Assert.Equal(3, snapshot.DaysFromHarvest); Assert.Equal(7, snapshot.DaysUntilExpiry); Assert.Equal(15m, snapshot.ShelfLifeConsumedPct);
        // Bản ghi cũ 30 ngày trước vẫn được tính vào lịch sử.
        Assert.Equal(4, snapshot.EnvStats!.LogCount); Assert.Equal(7m, snapshot.EnvStats.AvgTempC); Assert.Equal(78.3m, snapshot.EnvStats.AvgHumidityPct);
        Assert.Equal(1, snapshot.EnvStats.TempDeviationCount); Assert.Equal(2, snapshot.EnvStats.HumidityDeviationCount);
        Assert.Equal(29, snapshot.EnvStats.HistoryDays); Assert.Equal(0, snapshot.EnvStats.DaysSinceLastLog);
        Assert.Equal(4m, snapshot.EnvStats.LatestTempC); Assert.Equal(60m, snapshot.EnvStats.LatestHumidityPct);
    }

    [Fact]
    public async Task GroupThatFailsOnceIsRetriedSoNoLotIsLostToATransientError()
    {
        await using var db = Database(); var batches = await SeedAsync(db, 1);
        var model = new Mock<IForecastModelClient>(MockBehavior.Strict);
        model.SetupSequence(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("temporary"))
            .ReturnsAsync((ModelResponse(batches, 1), "model-x"));

        var (result, error) = await Service(db, model).GenerateForecastsAsync();

        Assert.Null(error); Assert.Equal(1, result!.AssessedBatchCount); Assert.Equal(0, result.UnassessedBatchCount);
        model.Verify(m => m.GenerateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task OutOfRangeCountsAreNotJudgedWhenNeitherBatchNorCropHasARange()
    {
        await using var db = Database(); var batch = (await SeedAsync(db))[0];
        db.Add(new EnvironmentLog { ProductBatch = batch, RecordedAt = DateTime.UtcNow.AddHours(-1), TemperatureC = 40, HumidityPct = 10 });
        await db.SaveChangesAsync();

        var stats = (await new ForecastInputCollector(db).CollectAsync(batch, default)).EnvStats!;

        Assert.Null(stats.TempDeviationCount); Assert.Null(stats.HumidityDeviationCount);
    }
}
