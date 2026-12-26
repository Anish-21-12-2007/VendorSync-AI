using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VendorSyncAI.Core;
using VendorSyncAI.Providers;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed class ComplianceFindingViewModel : Observable
{
    public ComplianceSeverity Severity { get; init; }
    public string Code { get; init; } = "";
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string FieldKey { get; init; } = "";
    public string? PriorSource { get; init; }
    public bool RequiresAcknowledgement { get; init; }
    public bool IsHighRisk => Severity == ComplianceSeverity.HighRisk;
    public bool IsWarning => Severity == ComplianceSeverity.Warning;
    public bool IsVerified => Severity == ComplianceSeverity.Verified;
    public string SeverityLabel => Severity switch
    {
        ComplianceSeverity.HighRisk => "HIGH RISK",
        ComplianceSeverity.Warning => "WARNING",
        _ => "VERIFIED"
    };
}

internal sealed class PendingRuleSuggestionViewModel : Observable
{
    private string canonicalKey = "";
    private string formatTransform = "";

    public string SourceLabel { get; init; } = "";
    public string OriginalValue { get; init; } = "";
    public string CorrectedValue { get; init; } = "";
    public string RuleType { get; init; } = ProceduralRuleTypes.FieldMappingRule;
    public string SourcePortal { get; init; } = "";
    public string PromptText { get; init; } = "";
    public string CanonicalKey { get => canonicalKey; set => Set(ref canonicalKey, value ?? ""); }
    public string FormatTransform { get => formatTransform; set => Set(ref formatTransform, value ?? ""); }
    public IReadOnlyList<string> CandidateKeys { get; } =
    [
        "company_legal_name", "full_name", "email", "phone", "gstin", "pan",
        "registered_address", "bank_account_number", "ifsc_code", "po_number",
        "payment_terms", "gst_certificate", "bank_letter_or_cancelled_cheque", "iso_certificate"
    ];
    public IReadOnlyList<string> CandidateTransforms { get; } =
    [
        "", "strip_spaces", "uppercase", "strip_spaces_and_uppercase", "digits_only", "trim_legal_punct"
    ];
}

internal sealed class PendingPdfFieldItem
{
    public string Key { get; init; } = "";
    public string Value { get; init; } = "";
    public string DisplayValue => ComplianceGuard.MaskSensitiveValue(Key, Value);
}

internal sealed class PendingPdfReviewViewModel
{
    public string FileName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public string DocumentKind { get; init; } = "unknown";
    public IReadOnlyList<PendingPdfFieldItem> ExtractedFields { get; init; } = [];
    public IReadOnlyList<ComplianceFindingViewModel> Findings { get; init; } = [];
    public bool HasHighRisk => Findings.Any(f => f.IsHighRisk);
    public string HeaderSummary => $"{FileName} · {ExtractedFields.Count} field(s) extracted" +
                                   (HasHighRisk ? " · HIGH RISK alert" : "");
}

internal sealed partial class WorkspaceViewModel
{
    private bool coldRunEnabled;
    private bool showCompareCard;
    private bool highRiskAcknowledged;
    private int manualFixesCount;
    private string compareSummaryText = "";
    private string webViewRuntimeBanner = "";
    private PendingRuleSuggestionViewModel? pendingRuleSuggestion;
    private PendingPdfReviewViewModel? pendingPdfReview;

    public ObservableCollection<ComplianceFindingViewModel> ComplianceFindings { get; } = [];

    public bool ColdRunEnabled
    {
        get => coldRunEnabled;
        set
        {
            if (Set(ref coldRunEnabled, value))
            {
                Changed(nameof(ColdRunStatusBadge));
                Changed(nameof(AutopilotModeBanner));
            }
        }
    }

    public string ColdRunStatusBadge => ColdRunEnabled ? "COLD RUN (BYPASS)" : "HINDSIGHT ON";
    public string AutopilotModeBanner => ColdRunEnabled
        ? "Cold Run active — bypassing Hindsight facts & learned rules."
        : IsHindsightCloudActive
            ? "Hindsight Cloud · facts, learned rules & discrepancy guard active."
            : "Local Mirror · facts, learned rules & discrepancy guard active.";

    public bool ShowCompareCard { get => showCompareCard; set => Set(ref showCompareCard, value); }
    public string CompareSummaryText { get => compareSummaryText; private set => Set(ref compareSummaryText, value); }
    public string WebViewRuntimeBanner { get => webViewRuntimeBanner; set => Set(ref webViewRuntimeBanner, value); }
    public bool HasWebViewRuntimeBanner => !string.IsNullOrWhiteSpace(webViewRuntimeBanner);

    public PendingRuleSuggestionViewModel? PendingRuleSuggestion
    {
        get => pendingRuleSuggestion;
        private set
        {
            if (Set(ref pendingRuleSuggestion, value))
                Changed(nameof(HasPendingRuleSuggestion));
        }
    }
    public bool HasPendingRuleSuggestion => pendingRuleSuggestion != null;

    public PendingPdfReviewViewModel? PendingPdfReview
    {
        get => pendingPdfReview;
        private set
        {
            if (Set(ref pendingPdfReview, value))
                Changed(nameof(HasPendingPdfReview));
        }
    }
    public bool HasPendingPdfReview => pendingPdfReview != null;

    public bool HasComplianceFindings => ComplianceFindings.Count > 0;
    public bool HasHighRiskDiscrepancy => ComplianceFindings.Any(f => f.IsHighRisk);
    public bool HighRiskNeedsAck => HasHighRiskDiscrepancy && !highRiskAcknowledged;
    public bool HighRiskAcknowledged
    {
        get => highRiskAcknowledged;
        set
        {
            if (Set(ref highRiskAcknowledged, value))
                Changed(nameof(HighRiskNeedsAck));
        }
    }

    public int AutopilotComplianceFlagCount => ComplianceFindings.Count(f => f.IsHighRisk || f.IsWarning);
    public int AutopilotManualFixesCount
    {
        get => manualFixesCount;
        private set
        {
            if (Set(ref manualFixesCount, value))
                Changed(nameof(AutopilotMetricsSummary));
        }
    }
    public string AutopilotMetricsFilled => AutopilotFields.Count == 0
        ? "0 / 0"
        : $"{AutopilotFields.Count(f => f.IsAutoFilled || f.IsFilledInChrome)} / {AutopilotFields.Count}";
    public string AutopilotTimeSavedText
    {
        get
        {
            int filled = AutopilotFields.Count(f => f.IsAutoFilled || f.IsFilledInChrome);
            int secs = filled * 22;
            if (secs <= 0) return "0s";
            int m = secs / 60, s = secs % 60;
            return m > 0 ? $"~{m}m {s:D2}s" : $"~{s}s";
        }
    }
    public string AutopilotMetricsSummary =>
        $"Auto-filled {AutopilotMetricsFilled} · Manual fixes {AutopilotManualFixesCount} · Flags {AutopilotComplianceFlagCount} · Saved {AutopilotTimeSavedText}";

    internal void UpdateWebViewRuntimeStatus(string? unavailableReason)
    {
        WebViewRuntimeBanner = unavailableReason ?? "";
        Changed(nameof(HasWebViewRuntimeBanner));
    }

    internal async Task<AutopilotPageInspection> PopulateEmbeddedInspectionAsync(
        AutopilotPageInspection inspection,
        EmbeddedWebViewHost host,
        bool autoFill,
        CancellationToken cancellation = default)
    {
        if (hindsightClient == null) return inspection;
        AutopilotPageTitle = string.IsNullOrWhiteSpace(inspection.Title) ? "Web form" : inspection.Title;
        AutopilotUrlInput = inspection.Url;
        AutopilotChromeStatus = host.IsReady
            ? $"Embedded WebView2 · {(ColdRunEnabled ? "Cold Run (memory bypassed)" : HindsightModeLabel)}"
            : "WebView2 unavailable · use ↗ Open in Chrome";

        if (ColdRunEnabled)
        {
            if (autoFill)
                await host.ClearFormValuesAsync(cancellation).ConfigureAwait(true);
            AutopilotFields.Clear();
            foreach (var f in inspection.Fields)
            {
                AutopilotFields.Add(new AutopilotFieldViewModel
                {
                    FieldId = f.FieldId,
                    Label = f.Label,
                    CanonicalKey = HindsightClient.CanonicalizeFieldKey(f.Label),
                    Kind = f.Kind,
                    Required = f.Required,
                    Accept = f.Accept,
                    Options = f.Options,
                    Value = "",
                    SourceKind = "NeedsInput",
                    SourceBadge = "Needs Input",
                    WhyProvenance = "Cold Run enabled — Hindsight memory & learned rules were bypassed for this run.",
                    IsAutoFilled = false,
                    IsFilledInChrome = false,
                    IsPersisted = false
                });
            }
            manualFixesCount = 0;
            highRiskAcknowledged = false;
            RunAutopilotComplianceChecks();
            NotifyAutopilotMetrics();
            AutopilotStatusText = $"Cold Run: {inspection.Fields.Count} field(s) detected · 0 auto-filled (Hindsight bypassed).";
            return inspection;
        }

        var labels = inspection.Fields.Select(f => f.Label).ToArray();
        var matches = await hindsightClient.LookupFormFactsWithProvenanceAsync(labels, coldRun: false, cancellation).ConfigureAwait(true);

        AutopilotFields.Clear();
        int filledCount = 0;
        int learnedRuleCount = 0;
        foreach (var f in inspection.Fields)
        {
            matches.TryGetValue(f.Label, out var match);
            string canonical = match?.CanonicalKey ?? HindsightClient.CanonicalizeFieldKey(f.Label);
            string val = match != null ? NormalizeAnswer(f, match.Value) : f.CurrentValue;

            bool canFill = match != null && !string.IsNullOrWhiteSpace(val) &&
                           !ContainsSessionSecret(val) && !EntryContent.LooksSecret(val) &&
                           (f.Kind != "file" || IsValidLocalAttachmentPath(val, f.Accept));

            bool verifiedInDom = false;
            if (autoFill && canFill && host.IsReady)
            {
                var fillRes = await host.FillFieldAsync(f, val, cancellation).ConfigureAwait(true);
                verifiedInDom = fillRes.Verified;
                if (verifiedInDom)
                {
                    filledCount++;
                    if (match!.SourceKind == "LearnedRule") learnedRuleCount++;
                }
            }

            string sourceKind = canFill
                ? match!.SourceKind
                : (f.Kind == "file" && !string.IsNullOrWhiteSpace(val) ? "FromPdf" : "NeedsInput");
            string badge = sourceKind switch
            {
                "LearnedRule" => "Learned Rule",
                "HindsightFact" => "Hindsight Fact",
                "FromPdf" => "From PDF",
                _ => "Needs Input"
            };
            string why = canFill
                ? match!.WhyProvenance + (verifiedInDom ? " Verified in WebView2 DOM readback." : "")
                : (f.Kind == "file"
                    ? "Attach a local PDF via the PDF Dropzone or Browse… button."
                    : "No matching Hindsight fact or learned rule yet. Answer once to teach VendorSync AI.");

            AutopilotFields.Add(new AutopilotFieldViewModel
            {
                FieldId = f.FieldId,
                Label = f.Label,
                CanonicalKey = canonical,
                Kind = f.Kind,
                Required = f.Required,
                Accept = f.Accept,
                Options = f.Options,
                Value = canFill ? val : f.CurrentValue,
                AutoFilledOriginalValue = canFill ? val : "",
                SourceKind = sourceKind,
                SourceBadge = badge,
                WhyProvenance = why,
                IsAutoFilled = canFill && (!autoFill || verifiedInDom),
                IsFilledInChrome = verifiedInDom,
                IsPersisted = canFill
            });
        }

        manualFixesCount = 0;
        highRiskAcknowledged = false;
        RunAutopilotComplianceChecks();
        NotifyAutopilotMetrics();
        await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);

        DispatchUi(() =>
        {
            AutopilotStatusText = inspection.Fields.Count == 0
                ? "No editable fields detected on this page."
                : autoFill
                    ? $"WebView2 auto-filled {filledCount} / {inspection.Fields.Count} field(s)" +
                      (learnedRuleCount > 0 ? $" ({learnedRuleCount} via Learned Rule)" : "") +
                      ". Submit remains manual — review compliance checks first."
                    : $"Detected {inspection.Fields.Count} field(s). Click Auto-Fill All to fill from Hindsight.";
        });
        return inspection;
    }

    internal async Task AutoFillAllEmbeddedAsync(EmbeddedWebViewHost host, CancellationToken cancellation = default)
    {
        if (AutopilotBusy || !host.IsReady) return;
        AutopilotBusy = true;
        try
        {
            if (ColdRunEnabled)
            {
                await host.ClearFormValuesAsync(cancellation).ConfigureAwait(true);
                foreach (var item in AutopilotFields)
                {
                    item.Value = "";
                    item.IsAutoFilled = false;
                    item.IsFilledInChrome = false;
                    item.SourceKind = "NeedsInput";
                    item.SourceBadge = "Needs Input";
                    item.WhyProvenance = "Cold Run enabled — Hindsight memory bypassed.";
                }
                RunAutopilotComplianceChecks();
                NotifyAutopilotMetrics();
                AutopilotStatusText = "Cold Run: 0 / " + AutopilotFields.Count + " filled (Hindsight bypassed).";
                return;
            }

            if (AutopilotFields.Count == 0)
            {
                var inspection = await host.InspectCurrentPageAsync(cancellation).ConfigureAwait(true);
                await PopulateEmbeddedInspectionAsync(inspection, host, autoFill: true, cancellation).ConfigureAwait(true);
                return;
            }

            // Re-run lookup for any empty fields, then push every populated field into WebView2 DOM
            if (hindsightClient != null)
            {
                var emptyLabels = AutopilotFields.Where(f => string.IsNullOrWhiteSpace(f.Value)).Select(f => f.Label).ToArray();
                if (emptyLabels.Length > 0)
                {
                    var matches = await hindsightClient.LookupFormFactsWithProvenanceAsync(emptyLabels, coldRun: false, cancellation).ConfigureAwait(true);
                    foreach (var item in AutopilotFields)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Value)) continue;
                        if (matches.TryGetValue(item.Label, out var m))
                        {
                            var field = new AutopilotFormField(item.FieldId, item.Label, item.Kind, "", item.Required, item.Options, item.Accept);
                            string norm = NormalizeAnswer(field, m.Value);
                            if (ContainsSessionSecret(norm) || EntryContent.LooksSecret(norm)) continue;
                            if (item.Kind == "file" && !IsValidLocalAttachmentPath(norm, item.Accept)) continue;
                            item.Value = norm;
                            item.AutoFilledOriginalValue = norm;
                            item.SourceKind = m.SourceKind;
                            item.SourceBadge = m.SourceBadge;
                            item.WhyProvenance = m.WhyProvenance;
                            item.IsPersisted = true;
                        }
                    }
                }
            }

            int verified = 0;
            foreach (var item in AutopilotFields)
            {
                if (string.IsNullOrWhiteSpace(item.Value)) continue;
                if (ContainsSessionSecret(item.Value) || EntryContent.LooksSecret(item.Value)) continue;
                var field = new AutopilotFormField(item.FieldId, item.Label, item.Kind, "", item.Required, item.Options, item.Accept);
                var fillRes = await host.FillFieldAsync(field, item.Value.Trim(), cancellation).ConfigureAwait(true);
                if (fillRes.Verified)
                {
                    verified++;
                    item.IsFilledInChrome = true;
                    item.IsAutoFilled = true;
                    if (!item.WhyProvenance.Contains("Verified in WebView2 DOM", StringComparison.Ordinal))
                        item.WhyProvenance += " Verified in WebView2 DOM readback.";
                }
            }

            RunAutopilotComplianceChecks();
            NotifyAutopilotMetrics();
            AutopilotStatusText = $"Verified {verified} / {AutopilotFields.Count} field(s) in embedded WebView2. Submit stays strictly manual.";
        }
        finally
        {
            AutopilotBusy = false;
        }
    }

    internal async Task RunColdVsHindsightComparisonAsync(EmbeddedWebViewHost host, CancellationToken cancellation = default)
    {
        if (hindsightClient == null) return;
        var labels = AutopilotFields.Select(f => f.Label).ToArray();
        if (labels.Length == 0 && host.IsReady)
        {
            var insp = await host.InspectCurrentPageAsync(cancellation).ConfigureAwait(true);
            labels = insp.Fields.Select(f => f.Label).ToArray();
        }
        if (labels.Length == 0)
        {
            CompareSummaryText = "Open a form in the right pane first to compare Cold Run vs. Hindsight.";
            ShowCompareCard = true;
            return;
        }

        var coldMatches = await hindsightClient.LookupFormFactsWithProvenanceAsync(labels, coldRun: true, cancellation).ConfigureAwait(true);
        var warmMatches = await hindsightClient.LookupFormFactsWithProvenanceAsync(labels, coldRun: false, cancellation).ConfigureAwait(true);
        int ruleCount = warmMatches.Values.Count(m => m.SourceKind == "LearnedRule");
        int savedSecs = warmMatches.Count * 22;
        string saved = savedSecs >= 60 ? $"~{savedSecs / 60}m {savedSecs % 60:D2}s" : $"~{savedSecs}s";
        CompareSummaryText =
            $"Cold Run: {coldMatches.Count} / {labels.Length} auto-filled ({labels.Length} manual)   vs.   " +
            $"Hindsight ON: {warmMatches.Count} / {labels.Length} auto-filled ({ruleCount} via Learned Rule, {Math.Max(0, labels.Length - warmMatches.Count)} remaining) · Est. time saved: {saved}";
        ShowCompareCard = true;
    }

    internal void RunAutopilotComplianceChecks()
    {
        var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in AutopilotFields)
        {
            if (f.Kind == "file" || string.IsNullOrWhiteSpace(f.Value)) continue;
            incoming[f.CanonicalKey] = f.Value.Trim();
            f.HasComplianceError = false;
            f.ComplianceNote = "";
            f.IsConflict = false;
        }

        IReadOnlyList<HindsightMemoryItem> history = hindsightClient?.GetCachedItems() ?? [];
        var report = ComplianceGuard.Evaluate(incoming, history, ColdRunEnabled);

        ComplianceFindings.Clear();
        foreach (var finding in report.Findings)
        {
            ComplianceFindings.Add(new ComplianceFindingViewModel
            {
                Severity = finding.Severity,
                Code = finding.Code,
                Title = finding.Title,
                Detail = finding.Detail,
                FieldKey = finding.FieldKey,
                PriorSource = finding.PriorSource,
                RequiresAcknowledgement = finding.RequiresAcknowledgement
            });

            foreach (var f in AutopilotFields.Where(x => string.Equals(x.CanonicalKey, finding.FieldKey, StringComparison.OrdinalIgnoreCase)))
            {
                if (finding.Severity == ComplianceSeverity.HighRisk)
                {
                    f.HasComplianceError = true;
                    f.IsConflict = true;
                    f.SourceKind = "Conflict";
                    f.SourceBadge = "Conflict";
                    f.ComplianceNote = finding.Title;
                }
                else if (finding.Severity == ComplianceSeverity.Warning && !f.HasComplianceError)
                {
                    f.HasComplianceError = true;
                    f.ComplianceNote = finding.Title;
                }
            }
        }

        Changed(nameof(HasComplianceFindings));
        Changed(nameof(HasHighRiskDiscrepancy));
        Changed(nameof(HighRiskNeedsAck));
        Changed(nameof(AutopilotComplianceFlagCount));
        Changed(nameof(AutopilotMetricsSummary));
    }

    internal void RecordEmbeddedUserEdit(UserFieldEditEvent edit)
    {
        var item = AutopilotFields.FirstOrDefault(f => f.FieldId == edit.FieldId);
        string label = !string.IsNullOrWhiteSpace(item?.Label) ? item.Label : edit.Label;
        string canonical = item?.CanonicalKey ?? HindsightClient.CanonicalizeFieldKey(label);
        string oldVal = item?.AutoFilledOriginalValue ?? edit.OldValue;
        string newVal = edit.NewValue.Trim();

        if (item != null)
        {
            item.Value = newVal;
            item.SourceKind = "NeedsInput";
            item.SourceBadge = "Edited by you";
            item.WhyProvenance = "Manually edited inside WebView2. Save as a Hindsight rule to apply on future portals.";
        }

        AutopilotManualFixesCount++;
        RunAutopilotComplianceChecks();

        if (string.IsNullOrWhiteSpace(newVal) || ContainsSessionSecret(newVal) || EntryContent.LooksSecret(newVal))
            return;

        string? transform = ProceduralRuleTransforms.SuggestTransform(oldVal, newVal, canonical);
        string ruleType = !string.IsNullOrWhiteSpace(transform)
            ? ProceduralRuleTypes.FormatPreference
            : ProceduralRuleTypes.FieldMappingRule;

        string portal = Uri.TryCreate(AutopilotUrlInput, UriKind.Absolute, out var u) ? u.Authority : "portal";
        string prompt = ruleType == ProceduralRuleTypes.FormatPreference
            ? $"Save format rule for '{canonical}' ({ProceduralRuleTransforms.DescribeTransform(transform)}) for future portals?"
            : $"Save this correction ('{label}' → '{canonical}') as a Hindsight rule for future portals?";

        PendingRuleSuggestion = new PendingRuleSuggestionViewModel
        {
            SourceLabel = label,
            OriginalValue = oldVal,
            CorrectedValue = newVal,
            CanonicalKey = canonical,
            FormatTransform = transform ?? "",
            RuleType = ruleType,
            SourcePortal = portal,
            PromptText = prompt
        };
    }

    internal async Task SavePendingRuleAsync()
    {
        if (pendingRuleSuggestion == null || hindsightClient == null) return;
        var s = pendingRuleSuggestion;
        string canonical = string.IsNullOrWhiteSpace(s.CanonicalKey)
            ? HindsightClient.CanonicalizeFieldKey(s.SourceLabel)
            : s.CanonicalKey.Trim();
        string? transform = string.IsNullOrWhiteSpace(s.FormatTransform) ? null : s.FormatTransform.Trim();
        string desc = s.RuleType == ProceduralRuleTypes.FormatPreference && transform != null
            ? $"Format '{canonical}' by applying {ProceduralRuleTransforms.DescribeTransform(transform)} (learned on {s.SourcePortal})."
            : $"Map form label '{s.SourceLabel}' to canonical key '{canonical}'" +
              (transform != null ? $" and {ProceduralRuleTransforms.DescribeTransform(transform)}" : "") +
              $" (learned on {s.SourcePortal}).";

        bool cloudRule = await hindsightClient.RetainProceduralRuleAsync(
            s.RuleType, s.SourceLabel, canonical, transform, desc, s.SourcePortal).ConfigureAwait(true);

        bool cloudVal = true;
        if (!string.IsNullOrWhiteSpace(s.CorrectedValue) && !ContainsSessionSecret(s.CorrectedValue))
        {
            cloudVal = await hindsightClient.RetainFormAnswerAsync(
                s.SourceLabel, canonical, s.CorrectedValue, AutopilotUrlInput).ConfigureAwait(true);
        }

        if (AutopilotFields.FirstOrDefault(f => string.Equals(f.Label, s.SourceLabel, StringComparison.OrdinalIgnoreCase)) is { } item)
        {
            item.SourceKind = "LearnedRule";
            item.SourceBadge = "Learned Rule";
            item.IsPersisted = true;
            item.IsAutoFilled = true;
            item.WhyProvenance = $"Saved as procedural rule in {Destination(cloudRule)}: {desc}";
        }

        PendingRuleSuggestion = null;
        await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);
        DispatchUi(() =>
        {
            AutopilotStatusText = $"Saved rule to {Destination(cloudRule)} ({Destination(cloudVal)}) for future portals.";
            NotifyAutopilotMetrics();
        });
    }

    internal void IgnorePendingRule() => PendingRuleSuggestion = null;

    internal async Task InspectDroppedPdfAsync(string filePath, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        if (!filePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            AutopilotStatusText = "PDF Dropzone supports .pdf supplier documents.";
            return;
        }
        try
        {
            IReadOnlyList<HindsightMemoryItem> history = hindsightClient?.GetCachedItems() ?? [];
            var extracted = await Task.Run(() => ComplianceGuard.ParseSupplierPdf(filePath, history), cancellation).ConfigureAwait(true);
            var fields = new Dictionary<string, string>(extracted.Fields, StringComparer.OrdinalIgnoreCase);

            // Optional Ollama qwen3:8b enrichment if deterministic extraction missed key fields
            if (fields.Count < 3 && profile?.Connection is IAgentProvider llm && !string.IsNullOrWhiteSpace(extracted.RawText))
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    cts.CancelAfter(TimeSpan.FromSeconds(profile.Saved.Kind == ProviderKind.Ollama ? 20 : 10));
                    string prompt = "Extract supplier fields (company_legal_name, gstin, pan, bank_account_number, ifsc_code, registered_address) as a compact JSON object ONLY. Omit missing keys.\n\n" +
                                    (extracted.RawText.Length > 3000 ? extracted.RawText[..3000] : extracted.RawText);
                    var reply = await llm.ContinueAsync(new AgentRequest(prompt, [], [], [], 16_384, 2048) { ReasoningEffort = "none" }, cts.Token).ConfigureAwait(true);
                    string raw = AssistantReply.StripThinking(reply.Text);
                    int s = raw.IndexOf('{'), e = raw.LastIndexOf('}');
                    if (s >= 0 && e > s)
                    {
                        using var doc = JsonDocument.Parse(raw[s..(e + 1)]);
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } v &&
                                !ContainsSessionSecret(v) && !EntryContent.LooksSecret(v))
                                fields.TryAdd(prop.Name, v.Trim());
                        }
                    }
                }
                catch { }
            }

            var report = ComplianceGuard.Evaluate(fields, history, ColdRunEnabled);
            PendingPdfReview = new PendingPdfReviewViewModel
            {
                FileName = extracted.FileName,
                FilePath = extracted.FilePath,
                DocumentKind = extracted.DocumentKind,
                ExtractedFields = fields
                    .Where(kv => kv.Key is not ("gst_certificate" or "bank_letter_or_cancelled_cheque" or "iso_certificate"))
                    .Select(kv => new PendingPdfFieldItem { Key = kv.Key, Value = kv.Value })
                    .ToArray(),
                Findings = report.Findings.Select(f => new ComplianceFindingViewModel
                {
                    Severity = f.Severity,
                    Code = f.Code,
                    Title = f.Title,
                    Detail = f.Detail,
                    FieldKey = f.FieldKey,
                    PriorSource = f.PriorSource,
                    RequiresAcknowledgement = f.RequiresAcknowledgement
                }).ToArray()
            };
            AutopilotStatusText = $"Parsed {extracted.FileName}: review {PendingPdfReview.ExtractedFields.Count} extracted field(s) before saving.";
        }
        catch (Exception ex)
        {
            AutopilotStatusText = $"Could not parse PDF: {SecretGuard.Redact(ex.Message)}";
        }
    }

    internal async Task ConfirmPdfSaveAndAttachAsync(EmbeddedWebViewHost host, CancellationToken cancellation = default)
    {
        if (pendingPdfReview == null || hindsightClient == null) return;
        var review = pendingPdfReview;

        // 1. Save extracted non-file fields into Hindsight + apply to matching form fields
        int savedCount = 0;
        foreach (var item in review.ExtractedFields)
        {
            if (ContainsSessionSecret(item.Value) || EntryContent.LooksSecret(item.Value)) continue;
            await hindsightClient.RetainFormAnswerAsync(item.Key, item.Key, item.Value, AutopilotUrlInput, cancellation).ConfigureAwait(true);
            savedCount++;

            foreach (var formField in AutopilotFields.Where(f => string.Equals(f.CanonicalKey, item.Key, StringComparison.OrdinalIgnoreCase)))
            {
                formField.Value = item.Value;
                formField.SourceKind = "FromPdf";
                formField.SourceBadge = "From PDF";
                formField.WhyProvenance = $"Extracted locally from '{review.FileName}' and confirmed by user.";
                formField.IsPersisted = true;
                if (host.IsReady)
                {
                    var af = new AutopilotFormField(formField.FieldId, formField.Label, formField.Kind, "", formField.Required, formField.Options, formField.Accept);
                    var res = await host.FillFieldAsync(af, item.Value, cancellation).ConfigureAwait(true);
                    formField.IsFilledInChrome = res.Verified;
                    formField.IsAutoFilled = res.Verified;
                }
            }
        }

        // 2. Attach PDF directly to matching file input in WebView2
        bool attached = false;
        if (review.DocumentKind != "unknown")
        {
            await hindsightClient.RetainFormAnswerAsync(review.DocumentKind, review.DocumentKind, review.FilePath, AutopilotUrlInput, cancellation).ConfigureAwait(true);
            var targetFile = AutopilotFields.FirstOrDefault(f =>
                f.Kind == "file" &&
                (string.Equals(f.CanonicalKey, review.DocumentKind, StringComparison.OrdinalIgnoreCase) ||
                 (review.DocumentKind == "gst_certificate" && f.Label.Contains("gst", StringComparison.OrdinalIgnoreCase)) ||
                 (review.DocumentKind == "bank_letter_or_cancelled_cheque" && (f.Label.Contains("bank", StringComparison.OrdinalIgnoreCase) || f.Label.Contains("cheque", StringComparison.OrdinalIgnoreCase))) ||
                 (review.DocumentKind == "iso_certificate" && f.Label.Contains("iso", StringComparison.OrdinalIgnoreCase))));
            if (targetFile != null)
            {
                targetFile.Value = review.FilePath;
                targetFile.SourceKind = "FromPdf";
                targetFile.SourceBadge = "From PDF";
                targetFile.WhyProvenance = $"Attached directly from PDF Dropzone ('{review.FileName}').";
                if (host.IsReady)
                {
                    var af = new AutopilotFormField(targetFile.FieldId, targetFile.Label, "file", "", targetFile.Required, [], targetFile.Accept);
                    var res = await host.FillFieldAsync(af, review.FilePath, cancellation).ConfigureAwait(true);
                    targetFile.IsFilledInChrome = res.Verified;
                    targetFile.IsAutoFilled = res.Verified;
                    attached = res.Verified;
                }
            }
        }

        PendingPdfReview = null;
        RunAutopilotComplianceChecks();
        NotifyAutopilotMetrics();
        await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);
        DispatchUi(() =>
            AutopilotStatusText = $"Saved {savedCount} field(s) from {review.FileName}" +
                                  (attached ? " and attached PDF in WebView2." : "."));
    }

    internal void DismissPdfReview() => PendingPdfReview = null;

    internal async Task OpenInChromeFallbackAsync(string? rawUrl = null)
    {
        string target = string.IsNullOrWhiteSpace(rawUrl) ? AutopilotUrlInput : rawUrl;
        if (string.IsNullOrWhiteSpace(target))
        {
            AutopilotStatusText = "Enter a URL first to open in Chrome.";
            return;
        }
        await AnalyzeUrlInVisibleChromeAsync(target).ConfigureAwait(true);
    }

    private void NotifyAutopilotMetrics()
    {
        NotifyAutopilotCounts();
        Changed(nameof(AutopilotMetricsFilled));
        Changed(nameof(AutopilotTimeSavedText));
        Changed(nameof(AutopilotMetricsSummary));
        Changed(nameof(AutopilotComplianceFlagCount));
    }
}
