using System.Text.Json;
using FluentAssertions;
using SAW.Infrastructure.AiChat.Rag;
using SAW.Infrastructure.AiForecast;
using Xunit;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class ForecastResponseParserTests
{
    private const string ChunkId = "knowledge/postharvest-causes.md#3";

    private static readonly KnowledgeHit Chunk = new(ChunkId, "knowledge/postharvest-causes.md", "Nguyên nhân hao hụt", 3, 0.8f,
        "Nhiệt độ cao hơn khoảng 15 °C làm tăng hô hấp và rút ngắn thời hạn bảo quản.");

    private static BatchFactSheet Sheet(long id = 42, string code = "LH-20261028-01", int? daysUntilExpiry = 7)
    {
        var snapshot = ForecastFactSheetTests.Snapshot(env: new EnvironmentStats(
            6.2m, 4.5m, 9.1m, 87m, TempDeviationCount: 3, LogCount: 72, HistoryDays: 72, HumidityDeviationCount: null),
            daysUntilExpiry: daysUntilExpiry);
        snapshot.Batch.ProductBatchId = id;
        snapshot.Batch.BatchCode = code;
        return ForecastFactSheet.Build(snapshot);
    }

    private static IReadOnlyDictionary<long, BatchFactSheet> Sheets(params BatchFactSheet[] sheets) =>
        sheets.ToDictionary(s => s.ProductBatchId);

    private static object Ev(string key, string value) => new { factKey = key, value };

    private static object Cause(string text = "Nhiệt độ vượt dải chuẩn nhiều lần.", object[]? evidence = null, string[]? citations = null) =>
        new { text, evidence = evidence ?? [Ev("env.tempOutOfRangeCount", "3")], citations = citations ?? [ChunkId] };

    private static object Action(string text = "Kiểm tra thiết bị làm mát của khu vực.", int causeIndex = 0,
        string actionCode = "CHECK_STORAGE_AREA", string reason = "Nhiệt độ đo vượt dải 3 lần.") =>
        new { text, causeIndex, actionCode, reason };

    private static string Response(long id = 42, bool atRisk = true, object[]? causes = null, object[]? actions = null,
        string[]? dataGaps = null, string? notAtRiskReason = null, object[]? notAtRiskEvidence = null) =>
        Wrap(Item(id, atRisk, causes, actions, dataGaps, notAtRiskReason, notAtRiskEvidence));

    private static object Item(long id, bool atRisk, object[]? causes = null, object[]? actions = null,
        string[]? dataGaps = null, string? notAtRiskReason = null, object[]? notAtRiskEvidence = null) => new
    {
        productBatchId = id, atRisk, causes = causes ?? (atRisk ? new object[] { Cause() } : Array.Empty<object>()),
        actions = actions ?? [], dataGaps = dataGaps ?? [], notAtRiskReason, notAtRiskEvidence = notAtRiskEvidence ?? []
    };

    private static string Wrap(params object[] items) => JsonSerializer.Serialize(new { assessments = items });

    private static BatchAssessment Parse(string json, BatchFactSheet? sheet = null, bool withChunk = true)
    {
        sheet ??= Sheet();
        var result = ForecastResponseParser.Parse(json, Sheets(sheet), withChunk ? [Chunk] : []);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        return result.Data![sheet.ProductBatchId];
    }

    [Fact]
    public void Parse_ValidAtRiskLot_KeepsCauseWithCanonicalEvidenceAndAction()
    {
        var assessment = Parse(Response(actions: [Action()]));

        assessment.Status.Should().Be(AssessmentStatus.AtRisk);
        var cause = assessment.Causes.Should().ContainSingle().Subject;
        cause.CitationChunkIds.Should().Equal(ChunkId);
        var evidence = cause.Evidence.Should().ContainSingle().Subject;
        evidence.FactKey.Should().Be("env.tempOutOfRangeCount");
        evidence.Value.Should().Be("3");
        evidence.Label.Should().Contain("ngoài dải chuẩn");
        var action = assessment.Actions.Should().ContainSingle().Subject;
        action.CauseIndex.Should().Be(0);
        action.OwnerRole.Should().Be("WAREHOUSE_MANAGER");
        action.ActionCode.Should().Be("CHECK_STORAGE_AREA");
        assessment.Discarded.Should().BeEmpty();
        assessment.RawJson.Should().Contain("productBatchId");
    }

    [Fact]
    public void Parse_AcceptsCodeFenceAndEvidenceValueWithUnitOrCommaDecimal()
    {
        var json = "```json\n" + Response(causes: [Cause(evidence: [Ev("env.tempMax", "9,1 °C")])]) + "\n```";

        Parse(json).Causes.Single().Evidence.Single().Value.Should().Be("9.1");
    }

    [Theory]
    [InlineData("")]
    [InlineData("không phải json")]
    [InlineData("{}")]
    [InlineData("{\"assessments\":{}}")]
    public void Parse_UnusableResponse_Fails(string json) =>
        ForecastResponseParser.Parse(json, Sheets(Sheet()), []).IsSuccess.Should().BeFalse();

    [Fact]
    public void Parse_MissingExtraDuplicateOrNonBooleanBatches_FailsWholeRequest()
    {
        var sheets = Sheets(Sheet(1, "A-1"), Sheet(2, "A-2"));

        ForecastResponseParser.Parse(Wrap(Item(1, false, notAtRiskReason: "x")), sheets, []).IsSuccess.Should().BeFalse();
        ForecastResponseParser.Parse(Wrap(Item(1, false), Item(1, false), Item(2, false)), sheets, []).IsSuccess.Should().BeFalse();
        ForecastResponseParser.Parse(Wrap(Item(1, false), Item(2, false), Item(3, false)), sheets, []).IsSuccess.Should().BeFalse();
        ForecastResponseParser.Parse("{\"assessments\":[{\"productBatchId\":1,\"atRisk\":\"yes\"},{\"productBatchId\":2,\"atRisk\":true}]}",
            sheets, []).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Parse_EvidenceWithUnknownKeyWrongValueOrMissingFact_IsDiscardedAndCauseDropped()
    {
        var assessment = Parse(Response(causes:
        [
            Cause(evidence: [Ev("bịa.khóa", "1")]),
            Cause(evidence: [Ev("env.tempOutOfRangeCount", "9")]),
            Cause(evidence: [Ev("env.humOutOfRangeCount", "0")]),
        ]));

        assessment.Status.Should().Be(AssessmentStatus.NoBasis);
        assessment.Causes.Should().BeEmpty();
        assessment.Discarded.Select(d => d.Reason).Should().Contain(r => r.Contains("không có trong bảng sự kiện"))
            .And.Contain(r => r.Contains("không khớp bảng sự kiện"))
            .And.Contain(r => r.Contains("Số liệu thiếu"));
    }

    [Fact]
    public void Parse_CauseKeepsOnlyItsValidEvidence()
    {
        var assessment = Parse(Response(causes:
            [Cause(evidence: [Ev("env.tempOutOfRangeCount", "3"), Ev("env.tempMax", "99")])]));

        assessment.Causes.Single().Evidence.Select(e => e.FactKey).Should().Equal("env.tempOutOfRangeCount");
        assessment.Discarded.Should().ContainSingle(d => d.Kind == "evidence");
    }

    [Fact]
    public void Parse_CauseWithoutValidCitationIsDropped_WhenDocumentsExist()
    {
        var assessment = Parse(Response(causes:
        [
            Cause(citations: []),
            Cause(citations: ["knowledge/lạ.md#9"]),
            Cause(citations: [ChunkId, "knowledge/lạ.md#9"]),
        ]));

        assessment.Causes.Should().ContainSingle().Which.CitationChunkIds.Should().Equal(ChunkId);
        assessment.Discarded.Should().Contain(d => d.Kind == "citation");
        assessment.Discarded.Count(d => d.Kind == "cause").Should().Be(2);
    }

    [Fact]
    public void Parse_NoRetrievedDocuments_CauseNeedsNoCitation()
    {
        var assessment = Parse(Response(causes: [Cause(citations: [])]), withChunk: false);

        assessment.Status.Should().Be(AssessmentStatus.AtRisk);
        assessment.Causes.Single().CitationChunkIds.Should().BeEmpty();
    }

    [Fact]
    public void Parse_AtRiskLotWithNoSurvivingCause_IsNotListedAsAtRisk()
    {
        var assessment = Parse(Response(causes: []));

        assessment.Status.Should().Be(AssessmentStatus.NoBasis);
        assessment.Actions.Should().BeEmpty();
        assessment.Discarded.Should().Contain(d => d.Reason.Contains("không còn nguyên nhân"));
    }

    [Fact]
    public void Parse_NumberNotInFactsOrCitedDocuments_DropsCause()
    {
        var assessment = Parse(Response(causes:
        [
            Cause(text: "Nhiệt độ vượt dải chuẩn 3 lần, cao hơn 41 °C so với chuẩn."),
            Cause(text: "Nhiệt độ đo cao nhất 9.1 °C trong 72 giờ, vượt 3 lần dải chuẩn."),
            Cause(text: "Theo tài liệu, trên 15 °C hô hấp tăng; lô đo 9,1 °C."),
        ]));

        assessment.Causes.Should().HaveCount(2);
        assessment.Discarded.Should().ContainSingle(d => d.Kind == "cause" && d.Reason.Contains("số 41"));
    }

    [Fact]
    public void Parse_BatchCodeAndFactKeysInTextAreNotTreatedAsNumbers()
    {
        var assessment = Parse(Response(causes:
            [Cause(text: "Lô LH-20261028-01 có env.tempOutOfRangeCount = 3, qc.criterion.9.value cần xem.")]));

        assessment.Causes.Should().ContainSingle();
    }

    [Fact]
    public void Parse_ActionMustLinkToSurvivingCauseAndIsRemappedAfterDrops()
    {
        var assessment = Parse(Response(
            causes: [Cause(citations: []), Cause(text: "Độ ẩm trung bình 87 % trong dải theo dõi.", evidence: [Ev("env.humAvg", "87")])],
            actions: [Action(causeIndex: 0), Action(text: "Nhập thêm nhật ký môi trường cho lô.", causeIndex: 1, actionCode: "RECORD_ENV_LOG", reason: "Độ ẩm đo 87 %."),
                Action(causeIndex: 7), Action(causeIndex: -1)]));

        assessment.Causes.Should().ContainSingle();
        var action = assessment.Actions.Should().ContainSingle().Subject;
        action.CauseIndex.Should().Be(0);
        action.OwnerRole.Should().Be("QC_STAFF");
        assessment.Discarded.Count(d => d.Kind == "action").Should().Be(3);
    }

    [Theory]
    [InlineData("Kiểm định lại chất lượng lô này.")]
    [InlineData("Chuyển vị trí lô sang khu mát hơn.")]
    [InlineData("CHUYỂN   KHO ngay hôm nay.")]
    [InlineData("Loại lô khỏi danh sách tồn.")]
    [InlineData("Sửa kết quả QC của phiếu gần nhất.")]
    public void Parse_ActionWithBannedPhrase_IsDiscarded(string text)
    {
        var assessment = Parse(Response(actions: [Action(text: text)]));

        assessment.Actions.Should().BeEmpty();
        assessment.Discarded.Should().ContainSingle(d => d.Kind == "action" && d.Reason.Contains("không hỗ trợ"));
    }

    [Fact]
    public void Parse_ActionWithBannedPhraseInReasonOrUnknownActionCodeOrBadNumber_IsDiscarded()
    {
        var assessment = Parse(Response(actions:
        [
            Action(reason: "Cần kiểm định lại để chắc chắn."),
            Action(actionCode: "TRANSFER_LOT_TO_OTHER_WAREHOUSE"),
            Action(text: "Hạ nhiệt độ kho xuống 2 °C trong 6 giờ."),
            Action(text: ""),
        ]));

        assessment.Actions.Should().BeEmpty();
        assessment.Discarded.Count(d => d.Kind == "action").Should().Be(4);
    }

    [Fact]
    public void Parse_KeepsAtMostThreeActionsPerLot()
    {
        var assessment = Parse(Response(actions: Enumerable.Range(0, 5).Select(i => Action(text: $"Kiểm tra thiết bị làm mát khu vực {(char)('A' + i)}.")).ToArray()));

        assessment.Actions.Should().HaveCount(ForecastActionPolicy.MaxActionsPerBatch);
        assessment.Discarded.Count(d => d.Kind == "action" && d.Reason.Contains("Vượt quá")).Should().Be(2);
    }

    [Fact]
    public void Parse_DataGapsKeepOnlyFactsThatAreReallyMissing()
    {
        var assessment = Parse(Response(dataGaps: ["env.humOutOfRangeCount", "env.count", "bịa.khóa", "env.humOutOfRangeCount"]));

        assessment.DataGaps.Select(g => g.FactKey).Should().Equal("env.humOutOfRangeCount");
        assessment.Discarded.Count(d => d.Kind == "dataGap").Should().Be(2);
    }

    [Fact]
    public void Parse_NotAtRiskLot_RequiresReasonWithVerifiableEvidence()
    {
        var ok = Parse(Response(atRisk: false, notAtRiskReason: "Nhiệt độ đo cao nhất 9.1 °C, số lần lệch là 3.",
            notAtRiskEvidence: [Ev("env.tempMax", "9.1")]));
        ok.Status.Should().Be(AssessmentStatus.NotAtRisk);
        ok.NotAtRiskReason.Should().Contain("9.1");
        ok.NotAtRiskEvidence.Should().ContainSingle().Which.FactKey.Should().Be("env.tempMax");

        Parse(Response(atRisk: false, notAtRiskReason: null, notAtRiskEvidence: [Ev("env.tempMax", "9.1")]))
            .Status.Should().Be(AssessmentStatus.NoBasis);
        Parse(Response(atRisk: false, notAtRiskReason: "Không thấy vấn đề."))
            .Status.Should().Be(AssessmentStatus.NoBasis);
        Parse(Response(atRisk: false, notAtRiskReason: "Không thấy vấn đề.", notAtRiskEvidence: [Ev("env.tempMax", "1")]))
            .Status.Should().Be(AssessmentStatus.NoBasis);
        Parse(Response(atRisk: false, notAtRiskReason: "Nhiệt độ thấp hơn 40 °C.", notAtRiskEvidence: [Ev("env.tempMax", "9.1")]))
            .Status.Should().Be(AssessmentStatus.NoBasis);
    }

    [Fact]
    public void Parse_NotAtRiskLotIgnoresCausesAndActionsAndRecordsThem()
    {
        var assessment = Parse(Response(atRisk: false, causes: [Cause()], actions: [Action()],
            notAtRiskReason: "Nhiệt độ cao nhất 9.1 °C.", notAtRiskEvidence: [Ev("env.tempMax", "9.1")]));

        assessment.Status.Should().Be(AssessmentStatus.NotAtRisk);
        assessment.Causes.Should().BeEmpty();
        assessment.Actions.Should().BeEmpty();
        assessment.Discarded.Should().Contain(d => d.Kind == "cause");
    }

    [Fact]
    public void Parse_MultipleLotsAreValidatedAgainstTheirOwnFactSheets()
    {
        var first = Sheet(1, "A-1");
        var secondSnapshot = ForecastFactSheetTests.Snapshot(env: new EnvironmentStats(6m, 5m, 7m, 85m, 0, 10, 72));
        secondSnapshot.Batch.ProductBatchId = 2;
        secondSnapshot.Batch.BatchCode = "A-2";
        var second = ForecastFactSheet.Build(secondSnapshot);

        var result = ForecastResponseParser.Parse(
            Wrap(Item(1, true), Item(2, true)), Sheets(first, second), [Chunk]);

        result.Data![1].Status.Should().Be(AssessmentStatus.AtRisk);
        // Lô 2 có tempOutOfRangeCount = 0 nên giá trị 3 của lô 1 không áp dụng được.
        result.Data[2].Status.Should().Be(AssessmentStatus.NoBasis);
    }

    [Fact]
    public void ActionPolicy_BannedPhraseDetectionIsCaseAndWhitespaceInsensitive()
    {
        ForecastActionPolicy.FindBannedPhrase("Đề nghị  Chuyển\nvị trí").Should().Be("chuyển vị trí");
        ForecastActionPolicy.FindBannedPhrase("Kiểm tra thiết bị làm mát").Should().BeNull();
        ForecastActionPolicy.FindBannedPhrase(null).Should().BeNull();
        ForecastActionPolicy.BannedPhrases.Should().OnlyHaveUniqueItems()
            .And.OnlyContain(p => p == p.ToLowerInvariant());
    }

    [Fact]
    public void Parse_ActionRoleComesFromCatalogNotFromAi()
    {
        var response = Response(actions:
        [
            new { text = "Ghi nhận thêm nhiệt độ thực tế của lô.", causeIndex = 0, actionCode = "RECORD_ENV_LOG", ownerRole = "WAREHOUSE_MANAGER", reason = "Nhiệt độ đo vượt dải 3 lần." }
        ]);

        var action = Parse(response).Actions.Should().ContainSingle().Subject;

        action.OwnerRole.Should().Be("QC_STAFF");
        action.ActionCode.Should().Be("RECORD_ENV_LOG");
    }

    [Theory]
    [InlineData("REVIEW_SALE_OFFER")]
    [InlineData("APPROVE_PENDING_ORDERS")]
    [InlineData("PICK_AND_ISSUE_ORDERS")]
    public void Parse_ActionThatNeedsUnexpiredLot_IsDiscardedWhenLotIsPastDeclaredExpiry(string code)
    {
        var expired = Sheet(daysUntilExpiry: -5);

        var assessment = Parse(Response(actions: [Action(text: "Ưu tiên xuất lô này cho khách.", actionCode: code)]), expired);

        assessment.Actions.Should().BeEmpty();
        assessment.Discarded.Should().ContainSingle(d => d.Kind == "action" && d.Reason.Contains("quá hạn"));
    }

    [Theory]
    [InlineData("CREATE_DISPOSAL_REQUEST", "OPERATION_STAFF")]
    [InlineData("CREATE_STOCK_COUNT", "OPERATION_STAFF")]
    [InlineData("REVIEW_STOCK_ADJUSTMENT", "WAREHOUSE_MANAGER")]
    public void Parse_StockHandlingActionsRemainAllowedForExpiredLot(string code, string role)
    {
        var expired = Sheet(daysUntilExpiry: -5);

        var assessment = Parse(Response(actions: [Action(text: "Xử lý tồn của lô theo quy trình.", actionCode: code)]), expired);

        assessment.Actions.Should().ContainSingle().Which.OwnerRole.Should().Be(role);
    }
}
