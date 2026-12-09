using System.Text.Json;

namespace SAW.Infrastructure.AiForecast;

/// <summary>
/// Schema JSON strict cho nhận định của AI. Không có mức rủi ro, phần trăm hao hụt hay điểm số:
/// AI chỉ nêu lô có nguy cơ hay không, nguyên nhân (kèm bằng chứng) và giải pháp.
/// </summary>
internal static class ForecastOutputSchema
{
    internal static readonly JsonElement Value = JsonSerializer.Deserialize<JsonElement>(Build());

    private static string Build() => Template.Replace("__ACTION_CODES__",
        string.Join(", ", ForecastActionCatalog.Codes.Select(c => "\"" + c + "\"")));

    private const string Template = """
        {
          "type": "object",
          "properties": {
            "assessments": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "productBatchId": { "type": "integer" },
                  "atRisk": { "type": "boolean" },
                  "causes": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": {
                        "text": { "type": "string" },
                        "evidence": {
                          "type": "array",
                          "items": {
                            "type": "object",
                            "properties": {
                              "factKey": { "type": "string" },
                              "value": { "type": "string" }
                            },
                            "required": ["factKey", "value"],
                            "additionalProperties": false
                          }
                        },
                        "citations": { "type": "array", "items": { "type": "string" } }
                      },
                      "required": ["text", "evidence", "citations"],
                      "additionalProperties": false
                    }
                  },
                  "actions": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": {
                        "text": { "type": "string" },
                        "causeIndex": { "type": "integer" },
                        "actionCode": { "type": "string", "enum": [__ACTION_CODES__] },
                        "reason": { "type": "string" }
                      },
                      "required": ["text", "causeIndex", "actionCode", "reason"],
                      "additionalProperties": false
                    }
                  },
                  "dataGaps": { "type": "array", "items": { "type": "string" } },
                  "notAtRiskReason": { "type": ["string", "null"] },
                  "notAtRiskEvidence": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "properties": {
                        "factKey": { "type": "string" },
                        "value": { "type": "string" }
                      },
                      "required": ["factKey", "value"],
                      "additionalProperties": false
                    }
                  }
                },
                "required": [
                  "productBatchId", "atRisk", "causes", "actions", "dataGaps",
                  "notAtRiskReason", "notAtRiskEvidence"
                ],
                "additionalProperties": false
              }
            }
          },
          "required": ["assessments"],
          "additionalProperties": false
        }
        """;
}
