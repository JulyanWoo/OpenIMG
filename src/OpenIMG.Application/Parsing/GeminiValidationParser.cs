using System.Text.Json;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Parsing;

public static class GeminiValidationParser
{
    public static GeminiValidationReport Parse(string rawResponse)
    {
        var cleaned = FurnitureAnalysisParser.CleanJsonContent(rawResponse);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new GeminiValidationReport
            {
                Decision = "UNCERTAIN",
                Notes = "Empty or unparseable response from Gemini comparative validator.",
                RawResponseJson = rawResponse
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(cleaned);
            var root = doc.RootElement;

            var decisionStr = GetStringProp(root, "decision").ToUpperInvariant().Trim();
            if (decisionStr != "PASS" && decisionStr != "FAIL")
            {
                decisionStr = "UNCERTAIN";
            }

            var furnDecisionStr = GetStringProp(root, "furnitureDecision").ToUpperInvariant().Trim();
            if (string.IsNullOrWhiteSpace(furnDecisionStr))
            {
                furnDecisionStr = decisionStr;
            }
            if (furnDecisionStr != "PASS" && furnDecisionStr != "FAIL")
            {
                furnDecisionStr = "UNCERTAIN";
            }

            var sceneDecisionStr = GetStringProp(root, "sceneCleanupDecision").ToUpperInvariant().Trim();
            if (string.IsNullOrWhiteSpace(sceneDecisionStr))
            {
                sceneDecisionStr = "NOT_APPLICABLE";
            }

            var reframingDecisionStr = GetStringProp(root, "reframingDecision").ToUpperInvariant().Trim();
            if (string.IsNullOrWhiteSpace(reframingDecisionStr))
            {
                reframingDecisionStr = "NOT_APPLICABLE";
            }

            var report = new GeminiValidationReport
            {
                GeometryChanged = GetBoolProp(root, "geometryChanged"),
                ColorsChanged = GetBoolProp(root, "colorsChanged"),
                ColorDistributionChanged = GetBoolProp(root, "colorDistributionChanged"),
                MaterialsChanged = GetBoolProp(root, "materialsChanged"),
                DoorsChanged = GetBoolProp(root, "doorsChanged"),
                DrawersChanged = GetBoolProp(root, "drawersChanged"),
                ShelvesChanged = GetBoolProp(root, "shelvesChanged"),
                HandlesChanged = GetBoolProp(root, "handlesChanged"),
                GlassChanged = GetBoolProp(root, "glassChanged"),
                PanelsChanged = GetBoolProp(root, "panelsChanged"),
                DecorativeElementsChanged = GetBoolProp(root, "decorativeElementsChanged"),
                StructuralElementsChanged = GetBoolProp(root, "structuralElementsChanged"),
                CameraCompositionSignificantlyChanged = GetBoolProp(root, "cameraCompositionSignificantlyChanged"),
                UnexpectedChanges = GetStringList(root, "unexpectedChanges"),
                UncertainChanges = GetStringList(root, "uncertainChanges"),
                Confidence = GetDoubleProp(root, "confidence", 0.0),
                FurnitureDecision = furnDecisionStr,
                SceneCleanupDecision = sceneDecisionStr,
                ReframingDecision = reframingDecisionStr,
                Decision = decisionStr,
                Notes = GetStringProp(root, "notes"),
                RawResponseJson = cleaned
            };

            // If any physical modification is flagged as true, FurnitureDecision and Overall Decision MUST be FAIL
            if (report.GeometryChanged ||
                report.ColorsChanged ||
                report.ColorDistributionChanged ||
                report.MaterialsChanged ||
                report.DoorsChanged ||
                report.DrawersChanged ||
                report.ShelvesChanged ||
                report.HandlesChanged ||
                report.GlassChanged ||
                report.PanelsChanged ||
                report.DecorativeElementsChanged ||
                report.StructuralElementsChanged ||
                report.FurnitureDecision == "FAIL")
            {
                report = report with { FurnitureDecision = "FAIL", Decision = "FAIL" };
            }
            else if (report.FurnitureDecision == "UNCERTAIN")
            {
                report = report with { Decision = "UNCERTAIN" };
            }
            else if (report.FurnitureDecision == "PASS")
            {
                if (report.SceneCleanupDecision == "EXCESSIVE" || report.ReframingDecision == "EXCESSIVE")
                {
                    report = report with { Decision = "UNCERTAIN" };
                }
                else if ((report.SceneCleanupDecision == "ACCEPTABLE" || report.SceneCleanupDecision == "NOT_APPLICABLE") &&
                         (report.ReframingDecision == "ACCEPTABLE" || report.ReframingDecision == "NOT_APPLICABLE"))
                {
                    report = report with { Decision = "PASS" };
                }
                else
                {
                    report = report with { Decision = "UNCERTAIN" };
                }
            }

            return report;
        }
        catch (Exception ex)
        {
            return new GeminiValidationReport
            {
                Decision = "UNCERTAIN",
                Notes = $"JSON parse error during Gemini validation: {ex.Message}",
                RawResponseJson = rawResponse
            };
        }
    }

    private static string GetStringProp(JsonElement el, string propName)
    {
        if (el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static bool GetBoolProp(JsonElement el, string propName)
    {
        if (el.TryGetProperty(propName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;
            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var b)) return b;
        }
        return false;
    }

    private static double GetDoubleProp(JsonElement el, string propName, double defaultVal)
    {
        if (el.TryGetProperty(propName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d)) return d;
            if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), out var parsed)) return parsed;
        }
        return defaultVal;
    }

    private static List<string> GetStringList(JsonElement el, string propName)
    {
        var list = new List<string>();
        if (el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
        }
        return list;
    }
}
