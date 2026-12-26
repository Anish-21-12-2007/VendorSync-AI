using System.Text.Json;
using System.Text.RegularExpressions;

namespace VendorSyncAI.Storage;

public static class ProceduralRuleTypes
{
    public const string FieldMappingRule = "field_mapping_rule";
    public const string FormatPreference = "format_preference";
    public const string CompliancePolicy = "compliance_policy";
}

public sealed record ProceduralRule(
    string RuleId,
    string RuleType,
    string SourceLabel,
    string CanonicalKey,
    string? FormatTransform,
    string Description,
    string? SourcePortal,
    string Source,
    DateTimeOffset? UpdatedAtUtc = null,
    string? DocumentId = null);

public sealed record FormFieldMatch(
    string CanonicalKey,
    string Value,
    string SourceKind,
    string SourceBadge,
    string WhyProvenance,
    string? PriorSource = null,
    DateTimeOffset? UpdatedAtUtc = null,
    string? DocumentId = null,
    ProceduralRule? AppliedRule = null);

public static class ProceduralRuleTransforms
{
    public static string Apply(string value, string? transform)
    {
        if (string.IsNullOrEmpty(value) || string.IsNullOrWhiteSpace(transform))
            return value;
        return transform.Trim().ToLowerInvariant() switch
        {
            "strip_spaces" => Regex.Replace(value, @"\s+", ""),
            "uppercase" => value.Trim().ToUpperInvariant(),
            "strip_spaces_and_uppercase" => Regex.Replace(value.Trim(), @"\s+", "").ToUpperInvariant(),
            "digits_only" => Regex.Replace(value, @"\D+", ""),
            "trim_legal_punct" => Regex.Replace(value.Trim(), @"[.,]+$", "").Trim(),
            _ => value
        };
    }

    public static string? SuggestTransform(string? originalValue, string correctedValue, string canonicalKey)
    {
        if (string.IsNullOrWhiteSpace(originalValue) || string.IsNullOrWhiteSpace(correctedValue))
            return null;
        string orig = originalValue.Trim();
        string corr = correctedValue.Trim();
        if (string.Equals(orig, corr, StringComparison.Ordinal))
            return null;

        if (string.Equals(Regex.Replace(orig, @"\s+", "").ToUpperInvariant(), corr, StringComparison.Ordinal) &&
            orig.Any(char.IsWhiteSpace) && orig.Any(char.IsLower))
            return "strip_spaces_and_uppercase";

        if (string.Equals(Regex.Replace(orig, @"\s+", ""), corr, StringComparison.Ordinal) &&
            orig.Any(char.IsWhiteSpace))
            return "strip_spaces";

        if (string.Equals(orig.ToUpperInvariant(), corr, StringComparison.Ordinal) && orig.Any(char.IsLower))
            return "uppercase";

        if (canonicalKey is "bank_account_number" &&
            string.Equals(Regex.Replace(orig, @"\D+", ""), corr, StringComparison.Ordinal))
            return "digits_only";

        if (canonicalKey is "company_legal_name" &&
            string.Equals(Regex.Replace(orig, @"[.,]+$", "").Trim(), corr, StringComparison.Ordinal))
            return "trim_legal_punct";

        return null;
    }

    public static string DescribeTransform(string? transform) => transform switch
    {
        "strip_spaces" => "strip spaces",
        "uppercase" => "convert to uppercase",
        "strip_spaces_and_uppercase" => "strip spaces & uppercase",
        "digits_only" => "keep digits only",
        "trim_legal_punct" => "trim trailing punctuation",
        _ => "custom normalization"
    };
}

public sealed partial class HindsightClient
{
    private const string ProceduralRuleMarker = "PROC_RULE_JSON:";

    public Task<bool> RetainProceduralRuleAsync(
        string ruleType,
        string sourceLabel,
        string canonicalKey,
        string? formatTransform = null,
        string? description = null,
        string? sourcePortal = null,
        CancellationToken cancellation = default)
    {
        string cleanType = string.IsNullOrWhiteSpace(ruleType) ? ProceduralRuleTypes.FieldMappingRule : ruleType.Trim();
        string cleanLabel = sourceLabel.Trim();
        string cleanCanonical = NormalizeKey(string.IsNullOrWhiteSpace(canonicalKey) ? cleanLabel : canonicalKey);
        string portal = string.IsNullOrWhiteSpace(sourcePortal) ? "portal" : sourcePortal.Trim();
        string desc = string.IsNullOrWhiteSpace(description)
            ? cleanType switch
            {
                ProceduralRuleTypes.FormatPreference => $"Format '{cleanCanonical}' by applying {ProceduralRuleTransforms.DescribeTransform(formatTransform)} (learned on {portal}).",
                ProceduralRuleTypes.CompliancePolicy => $"Compliance policy for '{cleanCanonical}': {cleanLabel}",
                _ => $"Map form label '{cleanLabel}' to canonical key '{cleanCanonical}'" +
                     (string.IsNullOrWhiteSpace(formatTransform) ? "" : $" and {ProceduralRuleTransforms.DescribeTransform(formatTransform)}") +
                     $" (learned on {portal})."
            }
            : description.Trim();

        string ruleId = cleanType switch
        {
            ProceduralRuleTypes.FormatPreference => $"fmt_{SafeDocSegment(cleanCanonical)}_{SafeDocSegment(formatTransform ?? "custom")}",
            ProceduralRuleTypes.CompliancePolicy => $"pol_{SafeDocSegment(cleanCanonical)}_{Guid.NewGuid().ToString("N")[..6]}",
            _ => $"map_{SafeDocSegment(NormalizeKey(cleanLabel))}_to_{SafeDocSegment(cleanCanonical)}"
        };

        var payload = new
        {
            rule_id = ruleId,
            rule_type = cleanType,
            source_label = cleanLabel,
            canonical_key = cleanCanonical,
            format_transform = formatTransform,
            description = desc,
            source_portal = portal
        };

        string content = $"{desc}\n{ProceduralRuleMarker}{JsonSerializer.Serialize(payload)}";
        string docId = $"vendorsyncai-proc-{SafeDocSegment(ruleId)}";
        return RetainAsync(
            key: ruleId,
            value: desc,
            layer: HindsightLayers.EnterpriseRule,
            content: content,
            documentId: docId,
            tags: [$"layer:{HindsightLayers.EnterpriseRule}", $"rule_type:{cleanType}", "rule:procedural"],
            cancellation: cancellation);
    }

    public async Task<IReadOnlyList<ProceduralRule>> RecallProceduralRulesAsync(CancellationToken cancellation = default)
    {
        var recalled = await RecallAsync(
            "procedural field mapping rule format preference compliance policy",
            HindsightLayers.EnterpriseRule,
            maxTokens: 2048,
            budget: "low",
            cancellation: cancellation).ConfigureAwait(false);

        var rules = new Dictionary<string, ProceduralRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in recalled.OrderBy(i => i.UpdatedAtUtc ?? DateTimeOffset.MinValue))
        {
            if (TryParseProceduralRule(item, out var parsed) && parsed != null)
                rules[parsed.RuleId] = parsed;
        }
        return rules.Values.OrderByDescending(r => r.UpdatedAtUtc ?? DateTimeOffset.MinValue).ToArray();
    }

    public static bool TryParseProceduralRule(HindsightMemoryItem item, out ProceduralRule? rule)
    {
        rule = null;
        if (string.IsNullOrWhiteSpace(item.Content)) return false;
        int idx = item.Content.IndexOf(ProceduralRuleMarker, StringComparison.Ordinal);
        if (idx < 0) return false;
        string jsonPart = item.Content[(idx + ProceduralRuleMarker.Length)..].Trim();
        int end = jsonPart.IndexOf('\n');
        if (end > 0) jsonPart = jsonPart[..end].Trim();
        try
        {
            using var doc = JsonDocument.Parse(jsonPart);
            var root = doc.RootElement;
            string id = root.TryGetProperty("rule_id", out var rid) ? rid.GetString() ?? item.Key ?? "" : item.Key ?? "";
            string type = root.TryGetProperty("rule_type", out var rt) ? rt.GetString() ?? ProceduralRuleTypes.FieldMappingRule : ProceduralRuleTypes.FieldMappingRule;
            string srcLabel = root.TryGetProperty("source_label", out var sl) ? sl.GetString() ?? "" : "";
            string canonical = root.TryGetProperty("canonical_key", out var ck) ? ck.GetString() ?? "" : "";
            string? transform = root.TryGetProperty("format_transform", out var ft) && ft.ValueKind == JsonValueKind.String ? ft.GetString() : null;
            string desc = root.TryGetProperty("description", out var ds) ? ds.GetString() ?? item.Value ?? "" : item.Value ?? "";
            string? portal = root.TryGetProperty("source_portal", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(canonical))
                return false;
            rule = new ProceduralRule(id, type, srcLabel, canonical, transform, desc, portal, item.Source, item.UpdatedAtUtc, item.DocumentId);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<Dictionary<string, FormFieldMatch>> LookupFormFactsWithProvenanceAsync(
        IEnumerable<string> fieldLabels,
        bool coldRun = false,
        CancellationToken cancellation = default)
    {
        var result = new Dictionary<string, FormFieldMatch>(StringComparer.OrdinalIgnoreCase);
        if (coldRun)
            return result;

        var labels = fieldLabels.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (labels.Length == 0) return result;

        var rules = await RecallProceduralRulesAsync(cancellation).ConfigureAwait(false);
        var rawFacts = await LookupFormFactsAsync(labels, cancellation).ConfigureAwait(false);

        // Also build a candidate pool keyed by canonical key so learned field_mapping_rules can resolve unseen labels!
        var candidates = await RecallAsync(
            "form field answers company legal name gstin pan bank account ifsc email phone address",
            null,
            maxTokens: 3072,
            budget: "mid",
            cancellation: cancellation).ConfigureAwait(false);
        var factPool = candidates
            .Where(i => i.Layer is not (HindsightLayers.WorkflowPref or HindsightLayers.EnterpriseRule) && !string.IsNullOrWhiteSpace(i.Value))
            .OrderByDescending(i => i.UpdatedAtUtc ?? DateTimeOffset.MinValue)
            .ToList();
        lock (gate)
        {
            foreach (var f in mirror.Facts.Values)
            {
                if (f.Layer == HindsightLayers.WorkflowPref) continue;
                factPool.Add(new HindsightMemoryItem("mirror:" + f.Key, f.Content, f.Layer, "local_mirror", f.Key, f.Value,
                    Tags: f.Tags, UpdatedAtUtc: f.UpdatedAtUtc, DocumentId: DocumentKey(f)));
            }
        }
        factPool = factPool.OrderByDescending(i => i.UpdatedAtUtc ?? DateTimeOffset.MinValue).ToList();

        foreach (var label in labels)
        {
            string normLabel = NormalizeKey(label);
            var mappingRule = rules.FirstOrDefault(r =>
                r.RuleType == ProceduralRuleTypes.FieldMappingRule &&
                NormalizeKey(r.SourceLabel) == normLabel);

            string effectiveCanonical = mappingRule?.CanonicalKey ?? CanonicalizeFieldKey(label);
            HindsightMemoryItem? fact = rawFacts.TryGetValue(label, out var direct) ? direct : null;
            if (fact == null && mappingRule != null)
            {
                fact = factPool.FirstOrDefault(c =>
                    string.Equals(CanonicalizeFieldKey(c.Key ?? ""), effectiveCanonical, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(NormalizeKey(c.Key ?? ""), effectiveCanonical, StringComparison.OrdinalIgnoreCase));
            }
            if (fact == null || string.IsNullOrWhiteSpace(fact.Value))
                continue;

            string value = fact.Value.Trim();
            ProceduralRule? appliedRule = mappingRule;
            string sourceKind = mappingRule != null ? "LearnedRule" : "HindsightFact";

            // Apply mapping rule's inline transform if present, plus any matching format_preference rule!
            if (mappingRule?.FormatTransform is { Length: > 0 } mapFmt)
            {
                value = ProceduralRuleTransforms.Apply(value, mapFmt);
            }
            var fmtRule = rules.FirstOrDefault(r =>
                r.RuleType == ProceduralRuleTypes.FormatPreference &&
                string.Equals(r.CanonicalKey, effectiveCanonical, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(r.FormatTransform));
            if (fmtRule != null)
            {
                string transformed = ProceduralRuleTransforms.Apply(value, fmtRule.FormatTransform);
                if (!string.Equals(transformed, value, StringComparison.Ordinal))
                {
                    value = transformed;
                    appliedRule = fmtRule;
                    sourceKind = "LearnedRule";
                }
            }

            string origin = fact.Source == "hindsight_cloud" ? "Hindsight Cloud" : "Local Mirror";
            string when = fact.UpdatedAtUtc is { } dt ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "saved session";
            string why = sourceKind == "LearnedRule" && appliedRule != null
                ? $"Applied learned rule '{appliedRule.Description}' (source: {(appliedRule.Source == "hindsight_cloud" ? "Hindsight Cloud" : "Local Mirror")}) using {origin} value ({fact.DocumentId ?? fact.Key ?? effectiveCanonical}, {when})."
                : $"Recalled from {origin} · key '{effectiveCanonical}' ({fact.DocumentId ?? fact.Key ?? effectiveCanonical}, {when}).";

            result[label] = new FormFieldMatch(
                CanonicalKey: effectiveCanonical,
                Value: value,
                SourceKind: sourceKind,
                SourceBadge: sourceKind == "LearnedRule" ? "Learned Rule" : "Hindsight Fact",
                WhyProvenance: why,
                PriorSource: origin,
                UpdatedAtUtc: fact.UpdatedAtUtc,
                DocumentId: fact.DocumentId,
                AppliedRule: appliedRule);
        }

        return result;
    }
}
