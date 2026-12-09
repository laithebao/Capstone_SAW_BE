using System.Text;

namespace SAW.Infrastructure.AiForecast;

/// <summary>
/// Rào chắn tất định cho giải pháp do AI đề xuất. Lớp chính là <see cref="ForecastActionCatalog"/>
/// (AI chỉ được chọn việc có thật trong SAW, vai trò do danh mục quyết định). Lớp phụ là danh sách cụm cấm
/// để chặn lời văn nhắc tới việc SAW không có; cần người nắm nghiệp vụ rà soát định kỳ, chỉ bắt được cụm đã liệt kê.
/// </summary>
public static class ForecastActionPolicy
{
    public const int MaxActionsPerBatch = 3;

    public static readonly IReadOnlySet<string> OwnerRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        "WAREHOUSE_MANAGER", "OPERATION_STAFF", "QC_STAFF", "ADMINISTRATOR"
    };

    public static readonly IReadOnlyList<string> BannedPhrases =
    [
        "kiểm định lại",
        "tái kiểm định",
        "kiểm tra lại qc",
        "chuyển vị trí",
        "đổi vị trí",
        "di dời",
        "chuyển kho",
        "chuyển sang kho",
        "loại lô",
        "loại bỏ lô",
        "sửa kết quả",
        "sửa qc",
        "chỉnh sửa kết quả",
        "thay đổi kết quả qc"
    ];

    /// <summary>Trả về cụm cấm đầu tiên có trong văn bản, hoặc null nếu hợp lệ.</summary>
    public static string? FindBannedPhrase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var normalized = Normalize(text);
        return BannedPhrases.FirstOrDefault(phrase => normalized.Contains(phrase, StringComparison.Ordinal));
    }

    internal static string Normalize(string text)
    {
        var composed = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var sb = new StringBuilder(composed.Length);
        var lastWasSpace = false;
        foreach (var ch in composed)
        {
            var isSpace = char.IsWhiteSpace(ch);
            if (isSpace && lastWasSpace)
                continue;

            sb.Append(isSpace ? ' ' : ch);
            lastWasSpace = isSpace;
        }

        return sb.ToString().Trim();
    }
}
