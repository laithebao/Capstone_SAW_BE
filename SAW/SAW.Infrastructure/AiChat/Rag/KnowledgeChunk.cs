namespace SAW.Infrastructure.AiChat.Rag;

/// <summary>
/// Một đoạn văn bản (chunk) từ tài liệu Knowledge Base.
/// </summary>
internal sealed record KnowledgeChunk(
    /// <summary>Nội dung văn bản gốc của chunk.</summary>
    string Content,
    /// <summary>Tên file nguồn (dùng để debug/trace và trích dẫn).</summary>
    string SourceFile,
    /// <summary>Thứ tự chunk trong file nguồn.</summary>
    int ChunkIndex,
    /// <summary>Tiêu đề tài liệu (dòng đầu tiên của file), dùng để hiển thị nguồn trích dẫn.</summary>
    string Title = "")
{
    internal const string KnowledgeDocType = "knowledge";
    internal const string GeneralDocType = "general";
    private const string KnowledgeFolderPrefix = "knowledge/";

    /// <summary>
    /// Loại tài liệu suy ra từ thư mục: file trong <c>knowledge/</c> là tài liệu kiến thức bảo quản,
    /// file ở nơi khác là tài liệu chung của chatbot.
    /// </summary>
    internal string DocType => SourceFile.StartsWith(KnowledgeFolderPrefix, StringComparison.Ordinal)
        ? KnowledgeDocType
        : GeneralDocType;
}
