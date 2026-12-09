using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SAW.Application.Features.SpoilageForecast;
using SAW.Domain.Entities;
using SAW.Infrastructure.AiChat.Rag;
using SAW.Infrastructure.Persistence;

namespace SAW.Infrastructure.AiForecast;

/// <summary>
/// AI phân tích lô có nguy cơ hao hụt: AI nhận định dựa trên bảng sự kiện từ cơ sở dữ liệu và tài liệu
/// kiến thức truy hồi bằng RAG; code chỉ cung cấp số liệu và kiểm tra tất định kết quả của AI.
/// </summary>
public sealed class SpoilageForecastService(
    AppDbContext db,
    IForecastModelClient forecastClient,
    ForecastInputCollector inputCollector,
    ForecastRetrievalPlanner retrievalPlanner,
    SpoilageRagOptions ragOptions,
    ILogger<SpoilageForecastService> logger) : ISpoilageForecastService
{
    // Mỗi request chứa số lô vừa phải để phản hồi có cấu trúc không bị cắt giữa chừng.
    internal const int BatchesPerModelRequest = 4;
    internal const int ModelAttemptsPerGroup = 2;
    internal const string SnapshotMethod = "AI_RAG_V1";
    internal const string NotRatedRiskLevel = "NOT_RATED";

    private const string ErrorUnavailable = "Dịch vụ AI tạm thời gián đoạn. Vui lòng thử lại sau.";
    private const string ErrorTimeout = "Hết thời gian chờ phản hồi của AI. Vui lòng thử lại sau.";
    private const string ErrorInvalid = "AI trả về nhận định thiếu hoặc không hợp lệ. Vui lòng thử lại.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<(SpoilageForecastEnvelope? Result, string? ErrorMessage)> GenerateForecastsAsync(
        CancellationToken ct = default)
    {
        var generatedAt = DateTime.UtcNow;
        var batches = await inputCollector.ListEligibleBatchesAsync(ct);
        if (batches.Count == 0)
            return (new SpoilageForecastEnvelope(0, 0, 0, ToVietnamTime(generatedAt), []), null);

        var snapshots = new List<ForecastInputSnapshot>(batches.Count);
        foreach (var batch in batches)
            snapshots.Add(await inputCollector.CollectAsync(batch, ct));

        var sheets = snapshots.Select(ForecastFactSheet.Build).ToArray();
        var retrieval = await retrievalPlanner.RetrieveAsync(sheets.Select(s => s.CropName), ct);
        if (retrieval.Status != KnowledgeRetrievalStatus.Ok)
        {
            logger.LogWarning("[AI-Assessment] Không có tài liệu tham chiếu (trạng thái {Status}); AI chỉ dựa trên số liệu.",
                retrieval.Status);
        }

        var systemPrompt = ForecastPromptBuilder.BuildSystemPrompt();
        // Tài liệu nghiệp vụ SAW giống nhau cho mọi nhóm lô.
        var systemChunks = retrieval.SystemChunks(ragOptions.MaxSystemChunksPerRequest);
        var outcomes = new Dictionary<long, RequestOutcome>(batches.Count);
        string? lastError = null;
        foreach (var group in sheets.Chunk(BatchesPerModelRequest))
        {
            var chunks = retrieval.ChunksFor(group.Select(s => s.CropName), ragOptions.MaxChunksPerRequest);
            // Thử lại một lần khi AI lỗi/bỏ sót lô để không để lô nào bị bỏ qua vì sự cố nhất thời.
            var outcome = await AssessGroupAsync(systemPrompt, group, chunks, systemChunks, ct);
            for (var attempt = 1; outcome.Error is not null && attempt < ModelAttemptsPerGroup; attempt++)
            {
                logger.LogWarning("[AI-Assessment] Thử lại nhóm lô lần {Attempt}.", attempt + 1);
                outcome = await AssessGroupAsync(systemPrompt, group, chunks, systemChunks, ct);
            }

            if (outcome.Error is not null)
                lastError = outcome.Error;

            foreach (var sheet in group)
                outcomes[sheet.ProductBatchId] = outcome;
        }

        // Không có lô nào được xét: trả lỗi và không lưu gì (không thay AI bằng quy tắc code).
        if (outcomes.Values.All(o => o.Error is not null))
            return (null, lastError ?? ErrorInvalid);

        var entities = new List<(AiRiskForecast Entity, ProductBatch Batch, AssessmentStatus Status)>(batches.Count);
        foreach (var snapshot in snapshots)
        {
            var batchId = snapshot.Batch.ProductBatchId;
            var outcome = outcomes[batchId];
            var assessment = outcome.Assessments is not null && outcome.Assessments.TryGetValue(batchId, out var parsed)
                ? parsed
                : BatchAssessment.Unassessed(batchId, outcome.Error ?? ErrorInvalid);
            var sheet = sheets.First(s => s.ProductBatchId == batchId);
            var entity = CreateEntity(snapshot, sheet, assessment, outcome, retrieval, systemChunks, generatedAt);
            entities.Add((entity, snapshot.Batch, assessment.Status));
        }

        db.AiRiskForecasts.AddRange(entities.Select(e => e.Entity));
        await db.SaveChangesAsync(ct);

        var responses = entities
            .Select(e => MapEntityToResponse(e.Entity, isFromCache: false, e.Batch))
            .OrderBy(r => r.BatchCode, StringComparer.Ordinal).ThenBy(r => r.ProductBatchId)
            .ToList();
        logger.LogInformation("[AI-Assessment] Đã lưu nhận định cho {BatchCount} lô: {AtRisk} có nguy cơ, {Unassessed} chưa xét được.",
            responses.Count, responses.Count(r => r.Status == SpoilageAssessmentStatus.AtRisk),
            responses.Count(r => r.Status == SpoilageAssessmentStatus.Unassessed));

        return (BuildEnvelope(batches.Count, responses, ToVietnamTime(generatedAt)), null);
    }

    private async Task<RequestOutcome> AssessGroupAsync(
        string systemPrompt, BatchFactSheet[] group, IReadOnlyList<KnowledgeHit> chunks,
        IReadOnlyList<KnowledgeHit> systemChunks, CancellationToken ct)
    {
        string json, model;
        try
        {
            var userPrompt = ForecastPromptBuilder.BuildUserPrompt(group, chunks, systemChunks);
            (json, model) = await forecastClient.GenerateAsync(systemPrompt, userPrompt, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("[AI-Assessment] Hết thời gian chờ phản hồi từ AI.");
            return RequestOutcome.Failed(ErrorTimeout, chunks);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("[AI-Assessment] Không thể lấy nhận định từ AI.");
            return RequestOutcome.Failed(ErrorUnavailable, chunks);
        }
        catch (JsonException)
        {
            logger.LogWarning("[AI-Assessment] AI không trả về kết quả hoàn chỉnh.");
            return RequestOutcome.Failed(ErrorInvalid, chunks);
        }

        var parsed = ForecastResponseParser.Parse(json, group.ToDictionary(s => s.ProductBatchId), chunks);
        if (parsed.Data is null)
        {
            logger.LogWarning("[AI-Assessment] Kết quả không hợp lệ: {Reason}", parsed.ErrorMessage);
            return RequestOutcome.Failed(ErrorInvalid, chunks, model);
        }

        return new RequestOutcome(parsed.Data, null, model, chunks);
    }

    private static AiRiskForecast CreateEntity(
        ForecastInputSnapshot snapshot, BatchFactSheet sheet, BatchAssessment assessment,
        RequestOutcome outcome, ForecastRetrieval retrieval, IReadOnlyList<KnowledgeHit> systemChunks, DateTime generatedAt)
    {
        var chunkMap = outcome.Chunks.ToDictionary(c => c.ChunkId, StringComparer.Ordinal);
        var cited = assessment.Causes.SelectMany(c => c.CitationChunkIds).Distinct(StringComparer.Ordinal)
            .Where(chunkMap.ContainsKey).Select(id => chunkMap[id]).ToArray();

        var snapshotJson = JsonSerializer.Serialize(new
        {
            method = SnapshotMethod,
            promptVersion = ForecastPromptBuilder.PromptVersion,
            status = assessment.Status.ToString(),
            batchCode = snapshot.Batch.BatchCode,
            factSheet = sheet.Facts.Select(f => new { key = f.Key, label = f.Label, value = f.Value, unit = f.Unit }),
            retrieval = new
            {
                status = retrieval.Status.ToString(),
                collection = retrieval.CollectionName,
                queries = retrieval.Queries,
                chunks = outcome.Chunks.Select(c => new { chunkId = c.ChunkId, score = c.Score }),
                systemChunks = systemChunks.Select(c => new { chunkId = c.ChunkId, score = c.Score })
            },
            sources = cited.Select(c => new { chunkId = c.ChunkId, title = c.Title, sourceFile = c.SourceFile,
                chunkIndex = c.ChunkIndex, score = c.Score, content = c.Content }),
            result = new
            {
                causes = assessment.Causes,
                actions = assessment.Actions,
                dataGaps = assessment.DataGaps,
                notAtRiskReason = assessment.NotAtRiskReason,
                notAtRiskEvidence = assessment.NotAtRiskEvidence
            },
            discarded = assessment.Discarded,
            rawAssessment = assessment.RawJson
        }, JsonOptions);

        return new AiRiskForecast
        {
            ProductBatchId = snapshot.Batch.ProductBatchId,
            RiskLevel = NotRatedRiskLevel,
            Recommendation = Truncate(Summarize(assessment), 1500),
            ModelVersion = outcome.Model,
            InputSnapshotJson = snapshotJson,
            GeneratedAt = generatedAt
        };
    }

    private static string Summarize(BatchAssessment a) => a.Status switch
    {
        AssessmentStatus.AtRisk => string.Join(" ", a.Causes.Select(c => c.Text)),
        AssessmentStatus.NotAtRisk => a.NotAtRiskReason ?? "AI không nêu nguy cơ.",
        AssessmentStatus.NoBasis => "AI không đưa đủ căn cứ kiểm chứng được cho lô này.",
        _ => "Chưa xét được."
    };

    private static string Truncate(string value, int max) => value.Length > max ? value[..(max - 3)] + "..." : value;

    public async Task<SpoilageForecastEnvelope> GetLatestForecastsAsync(CancellationToken ct = default)
    {
        var eligibleCount = await inputCollector.EligibleBatches.CountAsync(ct);
        var entities = await LatestEligibleForecasts().ToListAsync(ct);

        var responses = entities
            .Select(e => MapEntityToResponse(e, isFromCache: true))
            .Where(r => r.Status != SpoilageAssessmentStatus.Legacy)
            .OrderBy(r => r.BatchCode, StringComparer.Ordinal).ThenBy(r => r.ProductBatchId)
            .ToList();
        var generatedAt = responses.Count == 0 ? (DateTimeOffset?)null : responses.Max(r => r.GeneratedAt);
        return BuildEnvelope(eligibleCount, responses, generatedAt);
    }

    private static SpoilageForecastEnvelope BuildEnvelope(
        int eligibleCount, IReadOnlyList<SpoilageForecastResponse> responses, DateTimeOffset? generatedAt)
    {
        var assessed = responses.Count(r => r.Status is SpoilageAssessmentStatus.AtRisk
            or SpoilageAssessmentStatus.NotAtRisk or SpoilageAssessmentStatus.NoBasis);
        return new SpoilageForecastEnvelope(eligibleCount, assessed, Math.Max(0, eligibleCount - assessed),
            generatedAt, responses);
    }

    public async Task<SpoilageForecastResponse?> GetLatestForecastAsync(long productBatchId, CancellationToken ct = default)
    {
        var entity = await db.AiRiskForecasts
            .AsNoTracking()
            .Include(f => f.ProductBatch)
                .ThenInclude(b => b.CropType)
            .Where(f => f.ProductBatchId == productBatchId)
            .OrderByDescending(f => f.GeneratedAt)
            .ThenByDescending(f => f.AiRiskForecastId)
            .FirstOrDefaultAsync(ct);

        return entity == null ? null : MapEntityToResponse(entity, isFromCache: true);
    }

    public async Task<IReadOnlyList<SpoilageForecastResponse>> GetForecastHistoryAsync(
        long productBatchId,
        int count = 5,
        CancellationToken ct = default)
    {
        var entities = await db.AiRiskForecasts
            .AsNoTracking()
            .Include(f => f.ProductBatch)
                .ThenInclude(b => b.CropType)
            .Where(f => f.ProductBatchId == productBatchId)
            .OrderByDescending(f => f.GeneratedAt)
            .ThenByDescending(f => f.AiRiskForecastId)
            .Take(Math.Min(count, 20))
            .ToListAsync(ct);

        return entities.Select(e => MapEntityToResponse(e, isFromCache: false)).ToList();
    }

    private IQueryable<AiRiskForecast> LatestEligibleForecasts()
    {
        var eligible = inputCollector.EligibleBatches;
        return db.AiRiskForecasts
            .AsNoTracking()
            .Include(f => f.ProductBatch)
                .ThenInclude(b => b.CropType)
            .Where(f => eligible.Any(b => b.ProductBatchId == f.ProductBatchId)
                && f.AiRiskForecastId == f.ProductBatch.AiRiskForecasts
                    .OrderByDescending(latest => latest.GeneratedAt)
                    .ThenByDescending(latest => latest.AiRiskForecastId)
                    .Select(latest => latest.AiRiskForecastId)
                    .First());
    }

    private static SpoilageForecastResponse MapEntityToResponse(
        AiRiskForecast entity, bool isFromCache, ProductBatch? batch = null)
    {
        batch ??= entity.ProductBatch;
        var stored = ReadStoredAssessment(entity.InputSnapshotJson);
        return new SpoilageForecastResponse(
            ProductBatchId: entity.ProductBatchId,
            BatchCode: batch?.BatchCode ?? "",
            ProductName: batch?.ProductName ?? "",
            CropName: batch?.CropType?.CropName ?? "N/A",
            QualityGrade: batch?.QualityGrade,
            Status: stored.Status,
            AtRisk: stored.Status == SpoilageAssessmentStatus.AtRisk,
            Causes: stored.Causes,
            Actions: stored.Actions,
            DataGaps: stored.DataGaps,
            NotAtRiskReason: stored.NotAtRiskReason,
            GeneratedAt: ToVietnamTime(entity.GeneratedAt),
            IsFromCache: isFromCache,
            ModelVersion: entity.ModelVersion ?? ""
        );
    }

    private sealed record StoredAssessment(
        string Status,
        IReadOnlyList<ForecastCauseItem> Causes,
        IReadOnlyList<ForecastActionItem> Actions,
        IReadOnlyList<ForecastDataGapItem> DataGaps,
        string? NotAtRiskReason);

    private static readonly StoredAssessment LegacyAssessment =
        new(SpoilageAssessmentStatus.Legacy, [], [], [], null);

    /// <summary>Đọc lại kết quả đã kiểm tra từ snapshot; bản ghi không thuộc phương pháp hiện tại là bản cũ.</summary>
    private static StoredAssessment ReadStoredAssessment(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return LegacyAssessment;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Str(root, "method") != SnapshotMethod
                || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                return LegacyAssessment;

            var sources = new Dictionary<string, ForecastSourceItem>(StringComparer.Ordinal);
            if (root.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sourcesEl.EnumerateArray())
                {
                    var id = Str(s, "chunkId");
                    if (id is not null)
                        sources[id] = new ForecastSourceItem(id, Str(s, "title") ?? "", Str(s, "sourceFile") ?? "",
                            Truncate(Str(s, "content") ?? "", 600));
                }
            }

            var causes = Array(result, "causes").Select(c => new ForecastCauseItem(
                Str(c, "text") ?? "",
                Array(c, "evidence").Select(e => new ForecastEvidenceItem(
                    Str(e, "factKey") ?? "", Str(e, "label") ?? "", Str(e, "value") ?? "", Str(e, "unit"))).ToList(),
                Array(c, "citationChunkIds").Select(id => id.GetString() ?? "")
                    .Where(sources.ContainsKey).Select(id => sources[id]).ToList())).ToList();
            var actions = Array(result, "actions").Select(a => new ForecastActionItem(
                Str(a, "text") ?? "", a.TryGetProperty("causeIndex", out var ci) && ci.TryGetInt32(out var idx) ? idx : 0,
                Str(a, "ownerRole") ?? "", Str(a, "reason") ?? "", Str(a, "actionCode") ?? "")).ToList();
            var gaps = Array(result, "dataGaps")
                .Select(g => new ForecastDataGapItem(Str(g, "factKey") ?? "", Str(g, "label") ?? "")).ToList();

            return new StoredAssessment(
                MapStatus(Str(root, "status")), causes, actions, gaps, Str(result, "notAtRiskReason"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return LegacyAssessment;
        }
    }

    private static string MapStatus(string? status) => status switch
    {
        nameof(AssessmentStatus.AtRisk) => SpoilageAssessmentStatus.AtRisk,
        nameof(AssessmentStatus.NotAtRisk) => SpoilageAssessmentStatus.NotAtRisk,
        nameof(AssessmentStatus.NoBasis) => SpoilageAssessmentStatus.NoBasis,
        nameof(AssessmentStatus.Unassessed) => SpoilageAssessmentStatus.Unassessed,
        _ => SpoilageAssessmentStatus.Legacy
    };

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static IEnumerable<JsonElement> Array(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().ToList()
            : [];

    /// <summary>
    /// Chuyển đổi DateTime lưu dạng UTC sang DateTimeOffset chuẩn giờ Việt Nam (UTC+7).
    /// Giúp API JSON trả về offset +07:00 rõ ràng để giao diện Frontend luôn hiển thị đúng giờ Việt Nam.
    /// </summary>
    private static DateTimeOffset ToVietnamTime(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Utc
            ? dt
            : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

        return new DateTimeOffset(utc).ToOffset(TimeSpan.FromHours(7));
    }

    private sealed record RequestOutcome(
        IReadOnlyDictionary<long, BatchAssessment>? Assessments,
        string? Error,
        string Model,
        IReadOnlyList<KnowledgeHit> Chunks)
    {
        public static RequestOutcome Failed(string error, IReadOnlyList<KnowledgeHit> chunks, string model = "") =>
            new(null, error, model, chunks);
    }
}
