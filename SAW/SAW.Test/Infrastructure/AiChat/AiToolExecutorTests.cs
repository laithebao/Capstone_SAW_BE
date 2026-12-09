using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SAW.Application.Exceptions;
using SAW.Application.Features.DistributorOrders;
using SAW.Domain.Entities;
using SAW.Infrastructure.AiChat;
using SAW.Infrastructure.AiChat.Rag;
using SAW.Infrastructure.Persistence;
using Xunit;

namespace SAW.Test.Infrastructure.AiChat;

public sealed class AiToolExecutorTests
{
    private readonly AiToolExecutor _executor;

    public AiToolExecutorTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().Options;
        var db = new AppDbContext(options);
        var logger = NullLogger<AiToolExecutor>.Instance;
        var kbLogger = NullLogger<KnowledgeBaseService>.Instance;

        // Khởi tạo dummy KnowledgeBaseService
        var kbOptions = new AiChatOptions();
        var httpFactoryMock = new Moq.Mock<IHttpClientFactory>();
        var openAI = new OpenAIOptions { ApiKey = "test-key" };
        var embedder = new OpenAIEmbeddingService(httpFactoryMock.Object, openAI, NullLogger<OpenAIEmbeddingService>.Instance);
        var store = new QdrantKnowledgeStore(httpFactoryMock.Object, new QdrantOptions());
        var kb = new KnowledgeBaseService(embedder, [], kbOptions, openAI, store, kbLogger);

        _executor = new AiToolExecutor(db, logger, kb, Mock.Of<IDistributorOrderService>());
    }

    [Fact]
    public async Task ExecuteAsync_WithUnsupportedTool_ShouldReturnUnsupportedErrorJson()
    {
        // Arrange
        const string unknownTool = "DeleteEntireWarehouseDatabase";
        var args = new JsonObject();

        // Act
        var result = await _executor.ExecuteAsync(unknownTool, args, accountId: 1, CancellationToken.None);

        // Assert
        ExtractError(result).Should().Contain("không được hỗ trợ").And.Contain(unknownTool);
    }

    [Fact]
    public async Task ExecuteAsync_GetBatchSummary_WithNullArgs_ShouldReturnMissingArgumentError()
    {
        // Act
        var result = await _executor.ExecuteAsync("GetBatchSummary", null, accountId: 1, CancellationToken.None);

        // Assert
        result.Should().Contain("error");
        ExtractError(result).Should().Contain("Thiếu tham số");
    }

    [Fact]
    public async Task ExecuteAsync_GetBatchSummary_WithEmptyBatchCode_ShouldReturnMissingBatchCodeError()
    {
        // Arrange
        var args = new JsonObject
        {
            ["otherProp"] = "123"
        };

        // Act
        var result = await _executor.ExecuteAsync("GetBatchSummary", args, accountId: 1, CancellationToken.None);

        // Assert
        ExtractError(result).Should().Contain("Thiếu tham số batchCode");
    }

    [Fact]
    public async Task ExecuteAsync_GetStorageAdvice_WithMissingCropTypeId_ShouldReturnMissingKeyError()
    {
        // Arrange
        var args = new JsonObject();

        // Act
        var result = await _executor.ExecuteAsync("GetStorageAdvice", args, accountId: 1, CancellationToken.None);

        // Assert
        ExtractError(result).Should().Contain("Thiếu tham số: cropTypeId");
    }

    [Fact]
    public async Task ExecuteAsync_SearchKnowledgeBase_WithMissingQuery_ShouldReturnMissingKeyError()
    {
        // Arrange
        var args = new JsonObject();

        // Act
        var result = await _executor.ExecuteAsync("SearchKnowledgeBase", args, accountId: 1, CancellationToken.None);

        // Assert
        ExtractError(result).Should().Contain("Thiếu tham số: query");
    }

    [Theory]
    [InlineData("GetBatchSummary")]
    [InlineData("GetBatchQcReport")]
    public async Task ExecuteAsync_BatchTools_WithNullArgs_CatchesArgumentExceptionSafely(string toolName)
    {
        // Act
        var result = await _executor.ExecuteAsync(toolName, null, accountId: 99, CancellationToken.None);

        // Assert
        result.Should().NotBeNullOrWhiteSpace();
        result.Should().Contain("error");
    }

    [Theory]
    [InlineData("""{"search":"xoài","sort":"price_desc","page":0}""")]
    [InlineData("""{"search":"xoài","sort":"price_desc","page":2147483647}""")]
    [InlineData("""{"search":"xoài","sort":"unknown","page":1}""")]
    public async Task ExecuteAsync_SearchSaleLots_RejectsInvalidArguments(string args)
    {
        var result = await _executor.ExecuteAsync("SearchSaleLots", JsonNode.Parse(args), 1, CancellationToken.None);

        ExtractError(result).Should().Contain("tra cứu lô đang bán không hợp lệ");
    }

    [Theory]
    [InlineData("GetBatchSummary")]
    [InlineData("GetBatchQcReport")]
    public async Task ExecuteAsync_BatchTools_ReturnDataOnlyWhenDistributorMayViewLot(string tool)
    {
        await using var db = SeedLot(out var batchId);
        var orders = new Mock<IDistributorOrderService>(MockBehavior.Strict);
        orders.Setup(o => o.CanViewLotAsync(7, batchId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        orders.Setup(o => o.CanViewLotAsync(8, batchId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        orders.Setup(o => o.CanViewLotAsync(9, batchId, It.IsAny<CancellationToken>())).ThrowsAsync(new ForbiddenException("inactive"));
        var executor = new AiToolExecutor(db, NullLogger<AiToolExecutor>.Instance, null!, orders.Object);
        var args = JsonNode.Parse("""{"batchCode":"B-CHAT"}""");

        var allowed = JsonNode.Parse(await executor.ExecuteAsync(tool, args, 7, CancellationToken.None))!;
        // The in-memory DB has no completed QC inspection; access was still granted for the allowed distributor.
        allowed["message"]?.GetValue<string>().Should().NotContain("mở bán");

        foreach (var denied in new[] { 8, 9 })
        {
            var result = JsonNode.Parse(await executor.ExecuteAsync(tool, args, denied, CancellationToken.None))!;
            result["found"]!.GetValue<bool>().Should().BeFalse();
            result["message"]!.GetValue<string>().Should().Contain("không được mở bán").And.Contain("chưa từng mua");
            result.AsObject().ContainsKey("data").Should().BeFalse();
        }
    }

    private static AppDbContext SeedLot(out long batchId)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var batch = new ProductBatch
        {
            BatchCode = "B-CHAT", ProductName = "Mango", Unit = "kg", BatchStatus = "IN_STOCK", QualityGrade = "A", WeightInKg = 100,
            CropType = new CropType { CropCode = "MANGO", CropName = "Mango", CategoryName = "Fruit", IsActive = true },
            Supplier = new Supplier { SupplierCode = "S1", SupplierName = "Supplier", TaxCode = "1234567890", ContactPerson = "C", Address = "A" },
            GrowingArea = new GrowingArea { AreaName = "Area", Region = "South", Province = "P", District = "D", Ward = "W" }
        };
        db.ProductBatches.Add(batch);
        db.SaveChanges();
        batchId = batch.ProductBatchId;
        return db;
    }

    private static string ExtractError(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("error", out var err) ? err.GetString() ?? "" : "";
    }
}
