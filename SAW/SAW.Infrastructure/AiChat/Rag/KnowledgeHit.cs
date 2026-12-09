namespace SAW.Infrastructure.AiChat.Rag;

/// <summary>
/// Một đoạn tài liệu được truy hồi kèm nguồn để có thể trích dẫn và kiểm tra lại.
/// <see cref="ChunkId"/> có dạng <c>{SourceFile}#{ChunkIndex}</c> và ổn định giữa các lần truy hồi
/// khi nội dung tài liệu không đổi.
/// </summary>
public sealed record KnowledgeHit(
    string ChunkId,
    string SourceFile,
    string Title,
    int ChunkIndex,
    float Score,
    string Content)
{
    public static string MakeChunkId(string sourceFile, int chunkIndex) =>
        FormattableString.Invariant($"{sourceFile}#{chunkIndex}");
}

public enum KnowledgeRetrievalStatus
{
    /// <summary>Có ít nhất một đoạn tài liệu đạt ngưỡng liên quan.</summary>
    Ok,

    /// <summary>Kho hoạt động nhưng không có đoạn nào đủ liên quan.</summary>
    NoRelevantDocs,

    /// <summary>Kho chưa cấu hình, chưa lập chỉ mục hoặc lỗi kết nối.</summary>
    Unavailable
}

public sealed record KnowledgeRetrieval(KnowledgeRetrievalStatus Status, IReadOnlyList<KnowledgeHit> Hits)
{
    public static readonly KnowledgeRetrieval Unavailable = new(KnowledgeRetrievalStatus.Unavailable, []);
}
