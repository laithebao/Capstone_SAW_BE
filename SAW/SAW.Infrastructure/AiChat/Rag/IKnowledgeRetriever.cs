namespace SAW.Infrastructure.AiChat.Rag;

/// <summary>
/// Truy hồi tài liệu kiến thức kèm nguồn. Tách thành interface để các tính năng dùng RAG
/// (như phân tích lô có nguy cơ hao hụt) kiểm thử được mà không cần Qdrant/OpenAI.
/// </summary>
public interface IKnowledgeRetriever
{
    Task<IReadOnlyList<KnowledgeRetrieval>> RetrieveManyAsync(
        IReadOnlyList<string> queries, string? docType, int topK, float minScore, CancellationToken ct = default);

    Task<string?> GetActiveCollectionNameAsync(CancellationToken ct = default);
}
