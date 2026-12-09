namespace SAW.Infrastructure.AiForecast;

/// <summary>
/// Cấu hình kỹ thuật cho phần truy hồi tài liệu của phân tích hao hụt.
/// Không chứa ngưỡng nghiệp vụ nào để quyết định lô có nguy cơ.
/// </summary>
public sealed class SpoilageRagOptions
{
    /// <summary>Số đoạn tài liệu tối đa lấy cho mỗi câu truy vấn.</summary>
    public int TopK { get; init; } = 3;

    /// <summary>Điểm tương đồng cosine tối thiểu để một đoạn được đưa cho AI.</summary>
    public float MinChunkScore { get; init; } = 0.25f;

    /// <summary>Số đoạn tài liệu tối đa trong một lần gọi AI.</summary>
    public int MaxChunksPerRequest { get; init; } = 24;

    /// <summary>Số đoạn tài liệu nghiệp vụ SAW tối đa trong một lần gọi AI (không tính vào số đoạn bảo quản).</summary>
    public int MaxSystemChunksPerRequest { get; init; } = 8;
}
