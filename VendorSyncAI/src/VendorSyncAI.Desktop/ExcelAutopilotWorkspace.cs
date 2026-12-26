using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using VendorSyncAI.Core;
using VendorSyncAI.Providers;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed class ExcelColumnMappingViewModel : Observable
{
    private string canonicalKey = "";
    public string Header { get; init; } = "";
    public string Source { get; init; } = "alias";
    public string CanonicalKey { get => canonicalKey; set => Set(ref canonicalKey, value ?? ""); }
    public string SourceBadge => Source switch
    {
        "hindsight_rule" => "Auto-mapped from Hindsight",
        "ollama_qwen3" => "Mapped by qwen3:8b",
        "alias" => "Smart match",
        _ => "Unmapped"
    };
    public bool IsHindsightLearned => Source == "hindsight_rule";
    public bool IsMapped => !string.IsNullOrWhiteSpace(CanonicalKey);
}

internal sealed class ExcelRowItemViewModel
{
    public int RowIndex { get; init; }
    public Dictionary<string, string> Raw { get; init; } = [];
    public Dictionary<string, string> Canonical { get; init; } = [];
    public string VendorName => Canonical.GetValueOrDefault("company_legal_name") ?? Raw.Values.FirstOrDefault() ?? $"Row {RowIndex}";
    public string Gstin => ComplianceGuard.MaskSensitiveValue("gstin", Canonical.GetValueOrDefault("gstin") ?? "");
    public string Email => Canonical.GetValueOrDefault("email") ?? "";
    public string BankMasked => ComplianceGuard.MaskSensitiveValue("bank_account_number", Canonical.GetValueOrDefault("bank_account_number") ?? "");
    public string SummaryLine => $"{(string.IsNullOrWhiteSpace(Email) ? "No email" : Email)} · GSTIN: {Gstin} · Acct: {BankMasked}";
}

internal sealed class ExcelDraftFieldViewModel : Observable
{
    private string value = "";
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Value { get => value; set => Set(ref this.value, value ?? ""); }
}

internal sealed partial class WorkspaceViewModel
{
    private string excelFilePath = "";
    private string excelSheetName = "";
    private string excelStatusText = "Select or create a Vendor Master .xlsx file, then drop a PDF/photo or load from Hindsight.";
    private string excelSourceLabel = "Manual / empty";
    private string excelBrowserTargetUrl = "http://localhost:3010/kyc";
    private int excelTotalRows;
    private int excelFormulasPreserved;
    private bool excelBusy;
    private bool excelLearnedFromHindsight;

    public ObservableCollection<ExcelColumnMappingViewModel> ExcelColumns { get; } = [];
    public ObservableCollection<ExcelRowItemViewModel> ExcelRows { get; } = [];
    public ObservableCollection<ExcelDraftFieldViewModel> ExcelDraftFields { get; } = [];
    public ObservableCollection<ComplianceFindingViewModel> ExcelComplianceAlerts { get; } = [];

    public Command ExcelAutopilotPage { get; private set; } = null!;

    internal Func<string, object?, CancellationToken, Task<JsonNode>>? BackendPost { get; set; }
    internal Func<string, MultipartFormDataContent, CancellationToken, Task<JsonNode>>? BackendPostForm { get; set; }
    internal event Action<string, Dictionary<string, string>>? SendExcelRowToBrowserRequested;

    public bool InExcelAutopilot => page == "ExcelAutopilot";
    public string ExcelFilePath { get => excelFilePath; set => Set(ref excelFilePath, value ?? ""); }
    public string ExcelSheetName { get => excelSheetName; private set => Set(ref excelSheetName, value); }
    public string ExcelStatusText { get => excelStatusText; private set => Set(ref excelStatusText, value); }
    public string ExcelSourceLabel { get => excelSourceLabel; private set => Set(ref excelSourceLabel, value); }
    public string ExcelBrowserTargetUrl { get => excelBrowserTargetUrl; set => Set(ref excelBrowserTargetUrl, value ?? ""); }
    public int ExcelTotalRows { get => excelTotalRows; private set => Set(ref excelTotalRows, value); }
    public int ExcelFormulasPreserved { get => excelFormulasPreserved; private set => Set(ref excelFormulasPreserved, value); }
    public bool ExcelBusy { get => excelBusy; private set => Set(ref excelBusy, value); }
    public bool ExcelLearnedFromHindsight { get => excelLearnedFromHindsight; private set => Set(ref excelLearnedFromHindsight, value); }
    public bool HasExcelColumns => ExcelColumns.Count > 0;
    public bool HasExcelRows => ExcelRows.Count > 0;
    public bool HasExcelAlerts => ExcelComplianceAlerts.Count > 0;

    private static readonly (string Key, string Label)[] ExcelDraftSchema =
    [
        ("company_legal_name", "Company Legal Name"),
        ("full_name", "Primary Contact"),
        ("email", "Business / Accounts Email"),
        ("phone", "Contact Phone"),
        ("gstin", "GSTIN / Tax ID"),
        ("pan", "PAN / EIN"),
        ("address", "Registered Address"),
        ("bank_account_number", "Bank Account Number"),
        ("ifsc_code", "IFSC Code")
    ];

    private void InitializeExcelAutopilot()
    {
        ExcelAutopilotPage = new(() => Navigate("ExcelAutopilot"), () => Editable);
        ExcelDraftFields.Clear();
        foreach (var (k, label) in ExcelDraftSchema)
            ExcelDraftFields.Add(new ExcelDraftFieldViewModel { Key = k, Label = label, Value = "" });
    }

    internal async Task ExtractDocumentForExcelAsync(string filePath, CancellationToken ct = default)
    {
        if (ExcelBusy || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        ExcelBusy = true;
        ExcelStatusText = $"Extracting fields from {Path.GetFileName(filePath)}…";
        try
        {
            if (BackendPostForm == null)
            {
                ExcelStatusText = "Backend service not ready yet. Wait a second for the Backend lamp to turn green.";
                return;
            }
            using var form = new MultipartFormDataContent();
            await using var stream = File.OpenRead(filePath);
            using var fileContent = new StreamContent(stream);
            form.Add(fileContent, "file", Path.GetFileName(filePath));
            form.Add(new StringContent("true"), "use_llm");

            var json = await BackendPostForm("extract-document", form, ct).ConfigureAwait(true);
            string engine = json["engine"]?.ToString() ?? "parser";
            var fieldsObj = json["fields"]?.AsObject();
            int count = 0;
            if (fieldsObj != null)
            {
                foreach (var df in ExcelDraftFields)
                {
                    if (fieldsObj[df.Key]?.ToString() is { Length: > 0 } val)
                    {
                        df.Value = val;
                        count++;
                    }
                }
            }
            ApplyExcelAlerts(json["compliance_alerts"]?.AsArray());
            ExcelSourceLabel = $"{Path.GetFileName(filePath)} ({engine})";
            ExcelStatusText = $"Extracted {count} field(s) via {engine}." +
                              (json["has_high_risk"]?.GetValue<bool>() == true ? " Review HIGH RISK alert before filling Excel." : "");
        }
        catch (Exception ex)
        {
            ExcelStatusText = $"Extract failed: {Storage.SecretGuard.Redact(ex.Message)}";
        }
        finally { ExcelBusy = false; }
    }

    internal void LoadExcelDraftFromHindsight()
    {
        if (hindsightClient == null) return;
        var items = hindsightClient.GetCachedItems()
            .Where(i => i.Layer is HindsightLayers.FormFact or HindsightLayers.UserIdentity && !string.IsNullOrWhiteSpace(i.Value))
            .OrderByDescending(i => i.UpdatedAtUtc ?? DateTimeOffset.MinValue)
            .ToArray();
        int loaded = 0;
        foreach (var df in ExcelDraftFields)
        {
            string targetCanon = df.Key == "address" ? "registered_address" : df.Key;
            var hit = items.FirstOrDefault(i =>
                string.Equals(HindsightClient.CanonicalizeFieldKey(i.Key ?? ""), targetCanon, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.Key, df.Key, StringComparison.OrdinalIgnoreCase));
            if (hit?.Value is { Length: > 0 } val && !ContainsSessionSecret(val) && !EntryContent.LooksSecret(val))
            {
                df.Value = val;
                loaded++;
            }
        }
        var incoming = ExcelDraftFields.Where(f => !string.IsNullOrWhiteSpace(f.Value)).ToDictionary(f => f.Key, f => f.Value);
        var report = ComplianceGuard.Evaluate(incoming, hindsightClient.GetCachedItems(), coldRun: false);
        ExcelComplianceAlerts.Clear();
        foreach (var f in report.Findings)
            ExcelComplianceAlerts.Add(new ComplianceFindingViewModel
            {
                Severity = f.Severity, Code = f.Code, Title = f.Title, Detail = f.Detail, FieldKey = f.FieldKey, PriorSource = f.PriorSource
            });
        Changed(nameof(HasExcelAlerts));
        ExcelSourceLabel = HindsightModeLabel;
        ExcelStatusText = $"Loaded {loaded} field(s) from {HindsightModeLabel}.";
    }

    internal async Task CreateSampleExcelAsync(string? targetPath = null, CancellationToken ct = default)
    {
        if (ExcelBusy || BackendPost == null) return;
        ExcelBusy = true;
        try
        {
            var json = await BackendPost("excel/create-sample", new { path = targetPath }, ct).ConfigureAwait(true);
            string created = json["path"]?.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(created))
            {
                ExcelFilePath = created;
                ExcelBusy = false;
                await InspectExcelFileAsync(created, ct).ConfigureAwait(true);
            }
        }
        catch (Exception ex) { ExcelStatusText = $"Could not create sample workbook: {Storage.SecretGuard.Redact(ex.Message)}"; }
        finally { ExcelBusy = false; }
    }

    internal async Task InspectExcelFileAsync(string path, CancellationToken ct = default)
    {
        if (ExcelBusy || string.IsNullOrWhiteSpace(path) || BackendPost == null) return;
        ExcelBusy = true;
        ExcelStatusText = "Inspecting headers (streaming mode)…";
        try
        {
            var json = await BackendPost("excel/inspect", new { path, use_llm = true }, ct).ConfigureAwait(true);
            ExcelFilePath = json["path"]?.ToString() ?? path;
            ExcelSheetName = json["sheet_name"]?.ToString() ?? "";
            ExcelTotalRows = json["total_rows"]?.GetValue<int>() ?? 0;
            ExcelLearnedFromHindsight = json["learned_from_hindsight"]?.GetValue<bool>() == true;

            ExcelColumns.Clear();
            var mapDict = new Dictionary<string, string>();
            if (json["columns"] is JsonArray cols)
            {
                foreach (var c in cols)
                {
                    if (c == null) continue;
                    string h = c["header"]?.ToString() ?? "";
                    string ck = c["canonical_key"]?.ToString() ?? "";
                    string src = c["source"]?.ToString() ?? "unmapped";
                    if (!string.IsNullOrWhiteSpace(h))
                    {
                        ExcelColumns.Add(new ExcelColumnMappingViewModel { Header = h, CanonicalKey = ck, Source = src });
                        if (!string.IsNullOrWhiteSpace(ck)) mapDict[h] = ck;
                    }
                }
            }
            Changed(nameof(HasExcelColumns));

            // Load first page of rows for Excel -> Browser bridge
            var rowsJson = await BackendPost("excel/rows", new { path = ExcelFilePath, offset = 0, limit = 50, column_mapping = mapDict }, ct).ConfigureAwait(true);
            ExcelRows.Clear();
            if (rowsJson["rows"] is JsonArray arr)
            {
                foreach (var r in arr)
                {
                    if (r == null) continue;
                    var raw = new Dictionary<string, string>();
                    var canon = new Dictionary<string, string>();
                    if (r["raw"] is JsonObject ro)
                        foreach (var kv in ro) raw[kv.Key] = kv.Value?.ToString() ?? "";
                    if (r["canonical"] is JsonObject co)
                        foreach (var kv in co) canon[kv.Key] = kv.Value?.ToString() ?? "";
                    ExcelRows.Add(new ExcelRowItemViewModel
                    {
                        RowIndex = r["row_index"]?.GetValue<int>() ?? 0,
                        Raw = raw,
                        Canonical = canon
                    });
                }
            }
            Changed(nameof(HasExcelRows));
            ExcelStatusText = $"Loaded '{Path.GetFileName(ExcelFilePath)}' ({ExcelSheetName}) · {ExcelColumns.Count} column(s), {ExcelRows.Count} data row(s)" +
                              (ExcelLearnedFromHindsight ? " · auto-mapped from Hindsight." : ".");
        }
        catch (Exception ex) { ExcelStatusText = $"Inspect failed: {Storage.SecretGuard.Redact(ex.Message)}"; }
        finally { ExcelBusy = false; }
    }

    internal async Task FillExcelRowAsync(CancellationToken ct = default)
    {
        if (ExcelBusy || string.IsNullOrWhiteSpace(ExcelFilePath) || BackendPost == null) return;
        ExcelBusy = true;
        ExcelStatusText = "Writing vendor row safely (preserving formulas)…";
        try
        {
            var row = ExcelDraftFields
                .Where(f => !string.IsNullOrWhiteSpace(f.Value) && !ContainsSessionSecret(f.Value) && !EntryContent.LooksSecret(f.Value))
                .ToDictionary(f => f.Key, f => f.Value.Trim());
            var mapping = ExcelColumns
                .Where(c => !string.IsNullOrWhiteSpace(c.CanonicalKey))
                .ToDictionary(c => c.Header, c => c.CanonicalKey.Trim());

            var json = await BackendPost("excel/fill", new
            {
                path = ExcelFilePath,
                sheet_name = string.IsNullOrWhiteSpace(ExcelSheetName) ? null : ExcelSheetName,
                row,
                column_mapping = mapping,
                mode = "append",
                allow_duplicate = false
            }, ct).ConfigureAwait(true);

            ApplyExcelAlerts(json["compliance_alerts"]?.AsArray());
            if (json["duplicate_detected"]?.GetValue<bool>() == true && json["ok"]?.GetValue<bool>() != true)
            {
                ExcelStatusText = json["message"]?.ToString() ?? "Duplicate GSTIN detected — row skipped.";
                return;
            }
            string savedPath = json["saved_path"]?.ToString() ?? ExcelFilePath;
            int formulas = json["formulas_preserved"]?.GetValue<int>() ?? 0;
            bool fallback = json["fallback_used"]?.GetValue<bool>() == true;
            ExcelFormulasPreserved = formulas;
            ExcelFilePath = savedPath;
            ExcelStatusText = $"Saved row {json["row_index"]} ({json["cells_written"]} cells) · {formulas} formula(s) preserved" +
                              (fallback ? $" · Target was locked, wrote to {Path.GetFileName(savedPath)}" : "") +
                              " · Mapping saved to Hindsight.";
            ExcelBusy = false;
            await InspectExcelFileAsync(savedPath, ct).ConfigureAwait(true);
        }
        catch (Exception ex) { ExcelStatusText = $"Excel fill failed: {Storage.SecretGuard.Redact(ex.Message)}"; }
        finally { ExcelBusy = false; }
    }

    internal async Task SendExcelRowToBrowserAsync(ExcelRowItemViewModel row)
    {
        if (row == null) return;
        // Retain row values into working Hindsight memory so Browser Autopilot fills cleanly (NEVER auto-submits!)
        var mappedForBrowser = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in row.Canonical)
        {
            if (string.IsNullOrWhiteSpace(kv.Value) || ContainsSessionSecret(kv.Value) || EntryContent.LooksSecret(kv.Value)) continue;
            string browserKey = kv.Key == "address" ? "registered_address" : kv.Key;
            mappedForBrowser[browserKey] = kv.Value;
        }
        if (hindsightClient != null)
        {
            foreach (var kv in mappedForBrowser)
                await hindsightClient.RetainFormAnswerAsync(kv.Key, kv.Key, kv.Value, ExcelBrowserTargetUrl).ConfigureAwait(true);
            await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);
        }
        ColdRunEnabled = false;
        Navigate("BrowserAutopilot");
        SendExcelRowToBrowserRequested?.Invoke(ExcelBrowserTargetUrl, mappedForBrowser);
    }

    private void ApplyExcelAlerts(JsonArray? arr)
    {
        ExcelComplianceAlerts.Clear();
        if (arr != null)
        {
            foreach (var node in arr)
            {
                if (node == null) continue;
                string sev = node["severity"]?.ToString() ?? "verified";
                ExcelComplianceAlerts.Add(new ComplianceFindingViewModel
                {
                    Severity = sev switch
                    {
                        "high_risk" => ComplianceSeverity.HighRisk,
                        "warning" => ComplianceSeverity.Warning,
                        _ => ComplianceSeverity.Verified
                    },
                    Code = node["code"]?.ToString() ?? "",
                    Title = node["title"]?.ToString() ?? "",
                    Detail = node["detail"]?.ToString() ?? "",
                    FieldKey = node["field"]?.ToString() ?? ""
                });
            }
        }
        Changed(nameof(HasExcelAlerts));
    }
}
