using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SAW.Infrastructure.AiChat.Rag;

namespace SAW.Infrastructure.AiForecast;

public sealed record ForecastParseResult(
    bool IsSuccess,
    IReadOnlyDictionary<long, BatchAssessment>? Data,
    string? ErrorMessage)
{
    public static ForecastParseResult Success(IReadOnlyDictionary<long, BatchAssessment> data) => new(true, data, null);
    public static ForecastParseResult Failure(string error) => new(false, null, error);
}

/// <summary>
/// Phân tích và kiểm tra tất định phản hồi của AI. Cấu trúc sai (thiếu/dư/trùng lô) làm hỏng cả request.
/// Từng mục không kiểm chứng được (số liệu sai, nguồn lạ, giải pháp không gắn nguyên nhân hợp lệ...)
/// bị loại và ghi vào <see cref="BatchAssessment.Discarded"/>.
/// </summary>
public static partial class ForecastResponseParser
{
    private static readonly IReadOnlySet<decimal> NoNumbers = new HashSet<decimal>();

    public static ForecastParseResult Parse(
        string rawText,
        IReadOnlyDictionary<long, BatchFactSheet> sheets,
        IReadOnlyList<KnowledgeHit> chunks)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return ForecastParseResult.Failure("Phản hồi từ AI rỗng.");

        try
        {
            using var doc = JsonDocument.Parse(ExtractJsonContent(rawText));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("assessments", out var assessments)
                || assessments.ValueKind != JsonValueKind.Array)
                return ForecastParseResult.Failure("Thiếu danh sách nhận định.");

            var chunkMap = chunks.ToDictionary(c => c.ChunkId, StringComparer.Ordinal);
            var remaining = sheets.Keys.ToHashSet();
            var results = new Dictionary<long, BatchAssessment>();
            foreach (var item in assessments.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("productBatchId", out var idEl)
                    || idEl.ValueKind != JsonValueKind.Number
                    || !idEl.TryGetInt64(out var batchId)
                    || !remaining.Remove(batchId))
                    return ForecastParseResult.Failure("Kết quả có mã lô không hợp lệ hoặc bị trùng.");

                if (!item.TryGetProperty("atRisk", out var riskEl)
                    || riskEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return ForecastParseResult.Failure("Thiếu kết luận atRisk hợp lệ.");

                results.Add(batchId, Validate(item, batchId, riskEl.GetBoolean(), sheets[batchId], chunkMap));
            }

            return remaining.Count == 0
                ? ForecastParseResult.Success(results)
                : ForecastParseResult.Failure("Thiếu nhận định cho một số lô.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return ForecastParseResult.Failure($"Lỗi phân tích cú pháp kết quả JSON từ AI: {ex.Message}");
        }
    }

    private static BatchAssessment Validate(
        JsonElement item, long batchId, bool atRisk, BatchFactSheet sheet,
        IReadOnlyDictionary<string, KnowledgeHit> chunkMap)
    {
        var discarded = new List<DiscardedItem>();
        var rawJson = item.GetRawText();
        var lotNumbers = LotNumbers(sheet);
        var dataGaps = ValidateDataGaps(item, sheet, discarded);

        if (!atRisk)
        {
            var reason = ReadString(item, "notAtRiskReason");
            var evidence = ValidateEvidence(item, "notAtRiskEvidence", sheet, discarded, "notAtRiskEvidence");
            if (item.TryGetProperty("causes", out var ignored) && ignored.ValueKind == JsonValueKind.Array && ignored.GetArrayLength() > 0)
                discarded.Add(new DiscardedItem("cause", "AI kết luận không có nguy cơ nên các nguyên nhân kèm theo bị bỏ qua.", null));

            var failure = string.IsNullOrWhiteSpace(reason) ? "AI không nêu lý do cho kết luận không có nguy cơ."
                : evidence.Count == 0 ? "Lý do không có nguy cơ không dẫn được số liệu kiểm chứng."
                : FindUnknownNumber(reason, sheet, lotNumbers, NoNumbers) is { } n
                    ? $"Lý do không có nguy cơ chứa số {n} không khớp số liệu của lô."
                    : null;
            if (failure is not null)
            {
                discarded.Add(new DiscardedItem("notAtRiskReason", failure, reason));
                return new BatchAssessment(batchId, AssessmentStatus.NoBasis, [], [], dataGaps, null, [], discarded, rawJson);
            }

            return new BatchAssessment(batchId, AssessmentStatus.NotAtRisk, [], [], dataGaps,
                reason!.Trim(), evidence, discarded, rawJson);
        }

        var causes = new List<AssessmentCause>();
        var indexMap = new Dictionary<int, int>();
        if (item.TryGetProperty("causes", out var causesEl) && causesEl.ValueKind == JsonValueKind.Array)
        {
            var original = 0;
            foreach (var causeEl in causesEl.EnumerateArray())
            {
                var cause = ValidateCause(causeEl, original, sheet, lotNumbers, chunkMap, discarded);
                if (cause is not null)
                {
                    indexMap[original] = causes.Count;
                    causes.Add(cause);
                }

                original++;
            }
        }

        if (causes.Count == 0)
        {
            discarded.Add(new DiscardedItem("assessment",
                "AI nêu có nguy cơ nhưng không còn nguyên nhân nào kiểm chứng được.", null));
            return new BatchAssessment(batchId, AssessmentStatus.NoBasis, [], [], dataGaps, null, [], discarded, rawJson);
        }

        var actions = ValidateActions(item, causes, indexMap, sheet, lotNumbers, chunkMap, discarded);
        return new BatchAssessment(batchId, AssessmentStatus.AtRisk, causes, actions, dataGaps, null, [], discarded, rawJson);
    }

    private static AssessmentCause? ValidateCause(
        JsonElement causeEl, int index, BatchFactSheet sheet, IReadOnlySet<decimal> lotNumbers,
        IReadOnlyDictionary<string, KnowledgeHit> chunkMap, List<DiscardedItem> discarded)
    {
        var label = $"causes[{index}]";
        var text = ReadString(causeEl, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            discarded.Add(new DiscardedItem("cause", "Nguyên nhân không có nội dung.", label));
            return null;
        }

        var evidence = ValidateEvidence(causeEl, "evidence", sheet, discarded, label);
        if (evidence.Count == 0)
        {
            discarded.Add(new DiscardedItem("cause", "Nguyên nhân không còn bằng chứng số liệu hợp lệ.", text));
            return null;
        }

        var citations = new List<string>();
        if (causeEl.TryGetProperty("citations", out var citationsEl) && citationsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var citationEl in citationsEl.EnumerateArray())
            {
                var id = citationEl.ValueKind == JsonValueKind.String ? citationEl.GetString()?.Trim() : null;
                if (id is not null && chunkMap.ContainsKey(id))
                {
                    if (!citations.Contains(id, StringComparer.Ordinal))
                        citations.Add(id);
                }
                else
                {
                    discarded.Add(new DiscardedItem("citation", "Trích dẫn không thuộc tập tài liệu đã truy hồi.", id));
                }
            }
        }

        if (chunkMap.Count > 0 && citations.Count == 0)
        {
            discarded.Add(new DiscardedItem("cause", "Nguyên nhân không có trích dẫn tài liệu hợp lệ.", text));
            return null;
        }

        var citedNumbers = NumbersIn(citations.Select(id => chunkMap[id].Content));
        if (FindUnknownNumber(text, sheet, lotNumbers, citedNumbers) is { } unknown)
        {
            discarded.Add(new DiscardedItem("cause", $"Nguyên nhân chứa số {unknown} không khớp số liệu của lô hay tài liệu trích dẫn.", text));
            return null;
        }

        return new AssessmentCause(text.Trim(), evidence, citations);
    }

    private static IReadOnlyList<AssessmentEvidence> ValidateEvidence(
        JsonElement parent, string property, BatchFactSheet sheet, List<DiscardedItem> discarded, string where)
    {
        var valid = new List<AssessmentEvidence>();
        if (!parent.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
            return valid;

        foreach (var el in array.EnumerateArray())
        {
            var key = ReadString(el, "factKey")?.Trim();
            var value = ReadString(el, "value");
            var fact = key is null ? null : sheet.Find(key);
            var detail = $"{where}: {key}={value}";
            if (fact is null)
                discarded.Add(new DiscardedItem("evidence", "factKey không có trong bảng sự kiện của lô.", detail));
            else if (fact.IsMissing)
                discarded.Add(new DiscardedItem("evidence", "Số liệu thiếu không được dùng làm căn cứ.", detail));
            else if (!ValueMatches(fact, value))
                discarded.Add(new DiscardedItem("evidence", $"Giá trị không khớp bảng sự kiện (thực tế: {fact.Display}).", detail));
            else if (!valid.Any(e => e.FactKey == fact.Key))
                valid.Add(new AssessmentEvidence(fact.Key, fact.Label, fact.Value, fact.Unit));
        }

        return valid;
    }

    private static IReadOnlyList<AssessmentAction> ValidateActions(
        JsonElement item, IReadOnlyList<AssessmentCause> causes, IReadOnlyDictionary<int, int> indexMap,
        BatchFactSheet sheet, IReadOnlySet<decimal> lotNumbers,
        IReadOnlyDictionary<string, KnowledgeHit> chunkMap, List<DiscardedItem> discarded)
    {
        var actions = new List<AssessmentAction>();
        if (!item.TryGetProperty("actions", out var actionsEl) || actionsEl.ValueKind != JsonValueKind.Array)
            return actions;

        foreach (var el in actionsEl.EnumerateArray())
        {
            var text = ReadString(el, "text")?.Trim();
            var reason = ReadString(el, "reason")?.Trim() ?? "";
            var definition = ForecastActionCatalog.Find(ReadString(el, "actionCode"));
            if (string.IsNullOrWhiteSpace(text))
            {
                discarded.Add(new DiscardedItem("action", "Giải pháp không có nội dung.", null));
                continue;
            }

            if (!el.TryGetProperty("causeIndex", out var idxEl) || idxEl.ValueKind != JsonValueKind.Number
                || !idxEl.TryGetInt32(out var oldIndex) || !indexMap.TryGetValue(oldIndex, out var newIndex))
            {
                discarded.Add(new DiscardedItem("action", "Giải pháp không gắn với nguyên nhân còn hiệu lực.", text));
                continue;
            }

            if (definition is null)
            {
                discarded.Add(new DiscardedItem("action", "Mã việc không có trong danh mục chức năng của SAW.", text));
                continue;
            }

            if (definition.NeedsNotExpired && IsExpired(sheet))
            {
                discarded.Add(new DiscardedItem("action",
                    $"Việc {definition.Code} không làm được với lô đã quá hạn công bố (SAW chặn soạn, xuất và bán lô hết hạn).", text));
                continue;
            }

            var banned = ForecastActionPolicy.FindBannedPhrase(text) ?? ForecastActionPolicy.FindBannedPhrase(reason);
            if (banned is not null)
            {
                discarded.Add(new DiscardedItem("action", $"Giải pháp chứa việc SAW không hỗ trợ (\"{banned}\").", text));
                continue;
            }

            var citedNumbers = NumbersIn(causes[newIndex].CitationChunkIds.Select(id => chunkMap[id].Content));
            var unknown = FindUnknownNumber(text, sheet, lotNumbers, citedNumbers)
                ?? FindUnknownNumber(reason, sheet, lotNumbers, citedNumbers);
            if (unknown is not null)
            {
                discarded.Add(new DiscardedItem("action", $"Giải pháp chứa số {unknown} không khớp số liệu của lô hay tài liệu trích dẫn.", text));
                continue;
            }

            if (actions.Count >= ForecastActionPolicy.MaxActionsPerBatch)
            {
                discarded.Add(new DiscardedItem("action", $"Vượt quá {ForecastActionPolicy.MaxActionsPerBatch} giải pháp mỗi lô.", text));
                continue;
            }

            actions.Add(new AssessmentAction(text, newIndex, definition.OwnerRole, reason, definition.Code));
        }

        return actions;
    }

    /// <summary>Lô đã quá hạn công bố khi số ngày còn lại đến hạn là số âm.</summary>
    private static bool IsExpired(BatchFactSheet sheet) =>
        sheet.Find("daysUntilExpiry") is { IsMissing: false } fact
        && decimal.TryParse(fact.Value, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var days)
        && days < 0;

    private static IReadOnlyList<AssessmentDataGap> ValidateDataGaps(
        JsonElement item, BatchFactSheet sheet, List<DiscardedItem> discarded)
    {
        var gaps = new List<AssessmentDataGap>();
        if (!item.TryGetProperty("dataGaps", out var array) || array.ValueKind != JsonValueKind.Array)
            return gaps;

        foreach (var el in array.EnumerateArray())
        {
            var key = el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : null;
            var fact = key is null ? null : sheet.Find(key);
            if (fact is { IsMissing: true })
            {
                if (!gaps.Any(g => g.FactKey == fact.Key))
                    gaps.Add(new AssessmentDataGap(fact.Key, fact.Label));
            }
            else
            {
                discarded.Add(new DiscardedItem("dataGap", "factKey không phải số liệu đang thiếu của lô.", key));
            }
        }

        return gaps;
    }

    // ----- So khớp giá trị và số -----

    internal static bool ValueMatches(ForecastFact fact, string? aiValue)
    {
        if (string.IsNullOrWhiteSpace(aiValue))
            return false;

        var candidate = StripUnit(aiValue, fact.Unit);
        if (TryParseNumber(candidate, out var a) && TryParseNumber(fact.Value, out var b))
            return Math.Abs(a - b) <= 0.05m;

        return string.Equals(candidate.Trim(), fact.Value.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string StripUnit(string value, string? unit)
    {
        var v = value.Trim();
        if (!string.IsNullOrEmpty(unit) && v.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
            v = v[..^unit.Length].TrimEnd();

        return v;
    }

    private static bool TryParseNumber(string text, out decimal value) =>
        decimal.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);

    [GeneratedRegex(@"(?<![\w.])\d+(?:[.,]\d+)?")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\b[A-Za-z]+(?:\.[A-Za-z0-9]+)+\b")]
    private static partial Regex FactKeyPattern();

    private static IEnumerable<decimal> ExtractNumbers(string text)
    {
        foreach (Match m in NumberPattern().Matches(text))
        {
            if (TryParseNumber(m.Value, out var n))
                yield return n;
        }
    }

    private static IReadOnlySet<decimal> LotNumbers(BatchFactSheet sheet) =>
        sheet.Facts.Where(f => !f.IsMissing).SelectMany(f => ExtractNumbers(f.Value)).ToHashSet();

    private static IReadOnlySet<decimal> NumbersIn(IEnumerable<string> texts) =>
        texts.SelectMany(ExtractNumbers).ToHashSet();

    /// <summary>
    /// Trả về chuỗi số đầu tiên trong <paramref name="text"/> không có trong số liệu của lô hay tài liệu trích dẫn,
    /// hoặc null nếu mọi số đều hợp lệ. Mã lô và khóa số liệu được che trước khi so.
    /// </summary>
    private static string? FindUnknownNumber(
        string text, BatchFactSheet sheet, IReadOnlySet<decimal> lotNumbers, IReadOnlySet<decimal> citedNumbers)
    {
        var masked = text;
        if (!string.IsNullOrEmpty(sheet.BatchCode))
            masked = masked.Replace(sheet.BatchCode, " ", StringComparison.OrdinalIgnoreCase);

        masked = FactKeyPattern().Replace(masked, " ");
        foreach (Match m in NumberPattern().Matches(masked))
        {
            if (!TryParseNumber(m.Value, out var n))
                continue;

            if (!IsKnown(n, lotNumbers) && !IsKnown(n, citedNumbers))
                return m.Value;
        }

        return null;
    }

    private static bool IsKnown(decimal n, IReadOnlySet<decimal> known) =>
        known.Any(k => Math.Abs(k - n) <= 0.05m || (n == Math.Truncate(n) && Math.Round(k, 0, MidpointRounding.AwayFromZero) == n));

    private static string? ReadString(JsonElement el, string property) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static string ExtractJsonContent(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            var end = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (end > 7)
                return trimmed[7..end].Trim();
        }
        else if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var end = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (end > 3)
                return trimmed[3..end].Trim();
        }

        var firstBrace = trimmed.IndexOf('{');
        var lastBrace = trimmed.LastIndexOf('}');
        return firstBrace >= 0 && lastBrace > firstBrace ? trimmed[firstBrace..(lastBrace + 1)] : trimmed;
    }
}
