using SAW.Infrastructure.AiChat.Rag;

namespace SAW.Infrastructure.AiForecast;

/// <summary>Một câu truy vấn do code tạo (không phải do AI), cùng kết quả truy hồi để lưu vết.</summary>
public sealed record ForecastRetrievalQueryLog(
    string Query, string? CropName, KnowledgeRetrievalStatus Status, IReadOnlyList<string> ChunkIds);

/// <summary>Kết quả truy hồi tài liệu kiến thức cho cả lượt chạy.</summary>
public sealed class ForecastRetrieval
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<KnowledgeHit>> _byCrop;
    private readonly IReadOnlyList<KnowledgeHit> _general;
    private readonly IReadOnlyList<KnowledgeHit> _system;

    public ForecastRetrieval(
        KnowledgeRetrievalStatus status,
        IReadOnlyDictionary<string, IReadOnlyList<KnowledgeHit>> byCrop,
        IReadOnlyList<KnowledgeHit> general,
        IReadOnlyList<ForecastRetrievalQueryLog> queries,
        string? collectionName,
        IReadOnlyList<KnowledgeHit>? system = null)
    {
        Status = status;
        _byCrop = byCrop;
        _general = general;
        _system = system ?? [];
        Queries = queries;
        CollectionName = collectionName;
    }

    public KnowledgeRetrievalStatus Status { get; }
    public IReadOnlyList<ForecastRetrievalQueryLog> Queries { get; }
    public string? CollectionName { get; }

    public static ForecastRetrieval Unavailable { get; } =
        new(KnowledgeRetrievalStatus.Unavailable, new Dictionary<string, IReadOnlyList<KnowledgeHit>>(), [], [], null);

    /// <summary>
    /// Các đoạn tài liệu cho một nhóm loại cây: gộp, khử trùng theo <see cref="KnowledgeHit.ChunkId"/>,
    /// giữ các đoạn điểm cao nhất rồi sắp theo nguồn để thứ tự ổn định.
    /// </summary>
    public IReadOnlyList<KnowledgeHit> ChunksFor(IEnumerable<string> cropNames, int max)
    {
        var merged = new Dictionary<string, KnowledgeHit>(StringComparer.Ordinal);
        foreach (var hit in _general)
            merged[hit.ChunkId] = hit;

        foreach (var crop in cropNames.Select(CropKey).Distinct())
        {
            if (!_byCrop.TryGetValue(crop, out var hits))
                continue;

            foreach (var hit in hits.Where(h => !merged.TryGetValue(h.ChunkId, out var kept) || h.Score > kept.Score))
                merged[hit.ChunkId] = hit;
        }

        return merged.Values
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.SourceFile, StringComparer.Ordinal)
            .ThenBy(h => h.ChunkIndex)
            .Take(Math.Max(0, max))
            .OrderBy(h => h.SourceFile, StringComparer.Ordinal)
            .ThenBy(h => h.ChunkIndex)
            .ToArray();
    }

    /// <summary>
    /// Các đoạn tài liệu nghiệp vụ SAW (luồng nghiệp vụ, vai trò, việc làm được) để AI chọn giải pháp đúng hệ thống.
    /// Tách riêng khỏi tài liệu bảo quản nên không dùng để trích dẫn nguyên nhân.
    /// </summary>
    public IReadOnlyList<KnowledgeHit> SystemChunks(int max) =>
        _system.GroupBy(h => h.ChunkId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.SourceFile, StringComparer.Ordinal)
            .ThenBy(h => h.ChunkIndex)
            .Take(Math.Max(0, max))
            .OrderBy(h => h.SourceFile, StringComparer.Ordinal)
            .ThenBy(h => h.ChunkIndex)
            .ToArray();

    internal static string CropKey(string cropName) => cropName.Trim().ToUpperInvariant();
}

/// <summary>
/// Tạo câu truy vấn theo (loại cây × chủ đề cố định) và truy hồi tài liệu kiến thức.
/// AI không tự viết query nên việc truy hồi tái lập được và kiểm tra được.
/// </summary>
public sealed class ForecastRetrievalPlanner(IKnowledgeRetriever retriever, SpoilageRagOptions options)
{
    internal const string KnowledgeDocType = "knowledge";

    /// <summary>Tài liệu nghiệp vụ SAW nằm trong knowledge/ và có tên bắt đầu bằng "saw-".</summary>
    internal const string SystemDocPrefix = "knowledge/saw-";

    internal static bool IsSystemDoc(KnowledgeHit hit) =>
        hit.SourceFile.StartsWith(SystemDocPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Truy vấn cố định lấy tài liệu nghiệp vụ SAW, không phụ thuộc loại nông sản.</summary>
    public static readonly string[] SystemTopics =
    [
        "SAW sáu vai trò WAREHOUSE_MANAGER OPERATION_STAFF QC_STAFF ADMINISTRATOR SUPPLIER DISTRIBUTOR: ai làm được việc gì",
        "SAW giải pháp giảm hao hụt lô đang lưu kho: nhật ký nhiệt ẩm, kiểm đếm, phiếu loại bỏ, giá bán, duyệt và xuất đơn",
        "SAW lô quá hạn công bố không soạn, xuất, bán được; những việc SAW không có chức năng",
        "SAW luồng nhập kho, trạng thái lô, kiểm định QC và đơn hàng của nhà phân phối"
    ];

    public static readonly string[] CropTopics =
    [
        "nguyên nhân hao hụt sau thu hoạch phổ biến",
        "nhiệt độ bảo quản quá cao hoặc quá thấp, tổn thương lạnh",
        "độ ẩm bảo quản quá thấp hoặc quá cao, đọng sương, héo",
        "tuổi sau thu hoạch, lão hóa, thời hạn bảo quản",
        "hư hỏng do vi sinh vật, thối, nấm mốc"
    ];

    public static readonly string[] GeneralTopics =
    [
        "thông gió, nhiệt hô hấp, ethylene và xếp chung gây hư hỏng nông sản",
        "nhiệt độ dao động và hư hỏng cơ học gây hao hụt nông sản"
    ];

    public static IReadOnlyList<(string? Crop, string Query)> BuildQueries(IEnumerable<string> cropNames)
    {
        var queries = new List<(string?, string)>();
        foreach (var crop in cropNames.Where(c => !string.IsNullOrWhiteSpace(c) && c != "N/A")
                     .Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
            queries.AddRange(CropTopics.Select(topic => ((string?)crop, $"{crop}: {topic}")));

        queries.AddRange(GeneralTopics.Select(topic => ((string?)null, topic)));
        return queries;
    }

    public async Task<ForecastRetrieval> RetrieveAsync(IEnumerable<string> cropNames, CancellationToken ct)
    {
        var queries = BuildQueries(cropNames);
        var allQueries = queries.Select(q => q.Query).Concat(SystemTopics).ToArray();
        var results = await retriever.RetrieveManyAsync(allQueries,
            KnowledgeDocType, options.TopK, options.MinChunkScore, ct);

        if (results.Count != allQueries.Length || results.All(r => r.Status == KnowledgeRetrievalStatus.Unavailable))
            return ForecastRetrieval.Unavailable;

        var byCrop = new Dictionary<string, List<KnowledgeHit>>(StringComparer.Ordinal);
        var general = new List<KnowledgeHit>();
        var system = new List<KnowledgeHit>();
        var logs = new List<ForecastRetrievalQueryLog>(allQueries.Length);
        for (var i = 0; i < queries.Count; i++)
        {
            var (crop, query) = queries[i];
            var result = results[i];
            logs.Add(new ForecastRetrievalQueryLog(query, crop, result.Status, result.Hits.Select(h => h.ChunkId).ToArray()));
            // Tài liệu nghiệp vụ SAW không dùng để trích dẫn nguyên nhân bảo quản.
            var hits = result.Hits.Where(h => !IsSystemDoc(h)).ToArray();
            var target = crop is null
                ? general
                : byCrop.TryGetValue(ForecastRetrieval.CropKey(crop), out var existing)
                    ? existing
                    : byCrop[ForecastRetrieval.CropKey(crop)] = [];
            target.AddRange(hits);
        }

        for (var j = 0; j < SystemTopics.Length; j++)
        {
            var result = results[queries.Count + j];
            var hits = result.Hits.Where(IsSystemDoc).ToArray();
            logs.Add(new ForecastRetrievalQueryLog(SystemTopics[j], null, result.Status, hits.Select(h => h.ChunkId).ToArray()));
            system.AddRange(hits);
        }

        var anyHits = general.Count > 0 || byCrop.Values.Any(hits => hits.Count > 0);
        var collection = await retriever.GetActiveCollectionNameAsync(ct);
        return new ForecastRetrieval(
            anyHits ? KnowledgeRetrievalStatus.Ok : KnowledgeRetrievalStatus.NoRelevantDocs,
            byCrop.ToDictionary(p => p.Key, p => (IReadOnlyList<KnowledgeHit>)p.Value),
            general, logs, collection, system);
    }
}
