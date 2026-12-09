namespace SAW.Application.Features.SpoilageForecast;

public interface ISpoilageForecastService
{
    /// <summary>
    /// Cho AI phân tích tất cả lô IN_STOCK còn tồn dựa trên dữ liệu hệ thống và tài liệu kiến thức.
    /// Trả lỗi (và không lưu gì) khi AI không xét được lô nào.
    /// </summary>
    Task<(SpoilageForecastEnvelope? Result, string? ErrorMessage)> GenerateForecastsAsync(
        CancellationToken ct = default);

    /// <summary>Kết quả phân tích gần nhất đã lưu cho các lô còn đủ điều kiện (không gọi lại AI).</summary>
    Task<SpoilageForecastEnvelope> GetLatestForecastsAsync(CancellationToken ct = default);

    /// <summary>Kết quả phân tích gần nhất đã lưu của một lô (không gọi lại AI).</summary>
    Task<SpoilageForecastResponse?> GetLatestForecastAsync(
        long productBatchId,
        CancellationToken ct = default);

    /// <summary>Lịch sử các lần phân tích của một lô.</summary>
    Task<IReadOnlyList<SpoilageForecastResponse>> GetForecastHistoryAsync(
        long productBatchId,
        int count = 5,
        CancellationToken ct = default);
}
