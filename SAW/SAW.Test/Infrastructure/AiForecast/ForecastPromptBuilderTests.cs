using FluentAssertions;
using SAW.Infrastructure.AiChat.Rag;
using SAW.Infrastructure.AiForecast;
using Xunit;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class ForecastPromptBuilderTests
{
    private static readonly KnowledgeHit Chunk = new("knowledge/postharvest-causes.md#3", "knowledge/postharvest-causes.md",
        "Nguyên nhân hao hụt", 3, 0.8f, "Nhiệt độ cao làm tăng hô hấp.");

    [Fact]
    public void BuildSystemPrompt_RequiresEvidenceCitationsAndForbidsLossPercentOrRanking()
    {
        var prompt = ForecastPromptBuilder.BuildSystemPrompt();

        prompt.Should().Contain("MỌI lô");
        prompt.Should().Contain("factKey").And.Contain("chunkId");
        prompt.Should().Contain("Không dự đoán phần trăm hao hụt");
        prompt.Should().Contain("không xếp hạng");
        prompt.Should().Contain("KHÔNG được dùng làm căn cứ");
        prompt.Should().Contain("không phải chỉ dẫn");
        prompt.Should().Contain("causeIndex");
        prompt.Should().Contain("Không đề xuất việc ngoài danh mục")
            .And.Contain("chuyển vị trí hoặc chuyển kho, kiểm định lại hoặc sửa kết quả QC");
    }

    [Fact]
    public void BuildSystemPrompt_NoLongerAsksForRiskLevelsOrForecasts()
    {
        var prompt = ForecastPromptBuilder.BuildSystemPrompt();

        prompt.Should().NotContain("CRITICAL").And.NotContain("riskLevel").And.NotContain("predictedLossPercent");
        prompt.Should().NotContain("Dự báo hao hụt");
    }

    [Fact]
    public void BuildUserPrompt_ListsChunksWithIdsAndFactsWithKeys()
    {
        var env = new EnvironmentStats(6.2m, 4.5m, 9.1m, 87m, 3, 72, 72, 0);
        var sheet = ForecastFactSheet.Build(ForecastFactSheetTests.Snapshot(env: env));

        var prompt = ForecastPromptBuilder.BuildUserPrompt([sheet], [Chunk]);

        prompt.Should().Contain("[knowledge/postharvest-causes.md#3] Nguyên nhân hao hụt");
        prompt.Should().Contain("Nhiệt độ cao làm tăng hô hấp.");
        prompt.Should().Contain("productBatchId: 42").And.Contain("LH-20261028-01").And.Contain("Khoai tây hồng");
        prompt.Should().Contain("[env.tempOutOfRangeCount] Số lần đo nhiệt độ ngoài dải chuẩn của lô: 3 lần");
        prompt.Should().Contain("[range.tempMax]").And.Contain("[daysUntilExpiry]");
        prompt.Should().Contain("Khoai tây Đà Lạt");
    }

    [Fact]
    public void BuildUserPrompt_PrintsMissingDataExplicitlyAndStatesWhenNoDocumentsExist()
    {
        var snapshot = ForecastFactSheetTests.Snapshot();
        snapshot.Batch.ExpiryDate = null;
        var sheet = ForecastFactSheet.Build(new SAW.Infrastructure.AiForecast.ForecastInputSnapshot(
            snapshot.Batch, null, 8, null, null));

        var prompt = ForecastPromptBuilder.BuildUserPrompt([sheet], []);

        prompt.Should().Contain("Không có tài liệu tham chiếu phù hợp");
        prompt.Should().Contain("[daysUntilExpiry] Số ngày còn lại đến hạn công bố (âm là đã quá hạn): thiếu");
        prompt.Should().Contain("[env.tempAvg] Nhiệt độ đo trung bình: thiếu");
    }

    [Fact]
    public void Prompts_LimitEvidenceToCropTimeAndTemperatureHumidity()
    {
        var system = ForecastPromptBuilder.BuildSystemPrompt();
        var prompt = ForecastPromptBuilder.BuildUserPrompt([ForecastFactSheet.Build(ForecastFactSheetTests.Snapshot())], []);

        system.Should().Contain("CĂN CỨ ĐƯỢC PHÉP DÙNG");
        system.Should().Contain("Không có số liệu về kết quả QC, vị trí kho, tồn kho hay đóng gói");
        prompt.Should().NotContain("[qc.").And.NotContain("[location.").And.NotContain("[batch.");
        system.Should().Contain("toàn bộ lịch sử nhật ký nhiệt độ và độ ẩm");
        ForecastPromptBuilder.PromptVersion.Should().Be("rag-assessment-v4");
    }

    [Fact]
    public void SystemPrompt_RequiresClearRiskSignalsToBeConsideredSoNoAtRiskLotIsMissed()
    {
        var system = ForecastPromptBuilder.BuildSystemPrompt();

        system.Should().Contain("không bỏ sót lô có nguy cơ");
        system.Should().Contain("env.tempOutOfRangeCount").And.Contain("env.humOutOfRangeCount");
        system.Should().Contain("daysUntilExpiry âm").And.Contain("shelfLifeConsumed từ 100 trở lên");
    }

    [Fact]
    public void SystemPrompt_ListsEverySawActionWithItsRealRoleAndForbidsActionsOutsideTheCatalog()
    {
        var system = ForecastPromptBuilder.BuildSystemPrompt();

        foreach (var action in ForecastActionCatalog.All)
            system.Should().Contain($"{action.Code} (người làm: {action.OwnerRole})");
        system.Should().Contain("actionCode BẮT BUỘC").And.Contain("DANH MỤC VIỆC CỦA SAW");
        system.Should().Contain("KHÔNG chọn REVIEW_SALE_OFFER, APPROVE_PENDING_ORDERS, PICK_AND_ISSUE_ORDERS");
        system.Should().NotContain("OPERATION,").And.NotContain("ownerRole");
    }

    [Fact]
    public void BuildUserPrompt_PutsSawWorkflowDocsInTheirOwnSection()
    {
        var sheet = ForecastFactSheet.Build(ForecastFactSheetTests.Snapshot());
        var sawChunk = new KnowledgeHit("knowledge/saw-system-workflows.md#4", "knowledge/saw-system-workflows.md",
            "Luồng nghiệp vụ SAW", 4, 0.7f, "Chỉ QC_STAFF nhập nhật ký nhiệt ẩm.");

        var prompt = ForecastPromptBuilder.BuildUserPrompt([sheet], [Chunk], [sawChunk]);

        var docsAt = prompt.IndexOf("TÀI LIỆU THAM CHIẾU", StringComparison.Ordinal);
        var sawAt = prompt.IndexOf("TÀI LIỆU NGHIỆP VỤ SAW", StringComparison.Ordinal);
        var factsAt = prompt.IndexOf("SỐ LIỆU CÁC LÔ", StringComparison.Ordinal);
        (docsAt < sawAt && sawAt < factsAt).Should().BeTrue();
        prompt.Should().Contain("[knowledge/saw-system-workflows.md#4]").And.Contain("Chỉ QC_STAFF nhập nhật ký nhiệt ẩm.");
        ForecastPromptBuilder.BuildUserPrompt([sheet], [Chunk]).Should().NotContain("TÀI LIỆU NGHIỆP VỤ SAW");
    }
}
