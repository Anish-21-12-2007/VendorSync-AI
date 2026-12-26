using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VendorSyncAI.Core;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed record PendingDisambiguationState(
    string OriginalQuery,
    string TargetAction, // "excel" | "browser" | "both"
    IReadOnlyList<VendorEntityProfile> Candidates,
    int TurnsAsked = 1);

internal sealed class PendingChatDocChoice
{
    public string FileName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public Dictionary<string, string> Fields { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<ComplianceFindingViewModel> Alerts { get; init; } = [];
    public string SummaryText { get; init; } = "";
    public bool HasHighRisk => Alerts.Any(a => a.IsHighRisk);
}

internal sealed class PendingExcelLockNotice
{
    public string OriginalPath { get; init; } = "";
    public string SavedCopyPath { get; init; } = "";
    public string Message { get; init; } = "";
    public Dictionary<string, string> Row { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed partial class WorkspaceViewModel
{
    private string connectedExcelPath = "";
    private string connectedExcelSummary = "";
    private string chatLinkInput = "";
    private string chatLinkStatus = "";
    private bool isChatBrowserOpen;
    private string chatBrowserUrl = "";
    private string chatBrowserStatus = "Ready";
    private PendingDisambiguationState? pendingDisambiguation;
    private PendingChatDocChoice? pendingChatDocChoice;
    private PendingExcelLockNotice? pendingExcelLockNotice;

    // Testable/live routing hooks (never alter production safety)
    internal Action<string, bool>? ChatBrowserOpenRequested;
    internal Action<string>? ExternalChromeRouteRequested;
    internal Func<Dictionary<string, string>, IReadOnlyList<string>, Task<int>>? ChatBrowserFillDelegate;

    public string ConnectedExcelPath
    {
        get => connectedExcelPath;
        set
        {
            if (Set(ref connectedExcelPath, value ?? ""))
            {
                Changed(nameof(HasConnectedExcel));
                Changed(nameof(ConnectedExcelName));
            }
        }
    }
    public bool HasConnectedExcel => !string.IsNullOrWhiteSpace(connectedExcelPath);
    public string ConnectedExcelName => string.IsNullOrWhiteSpace(connectedExcelPath) ? "" : Path.GetFileName(connectedExcelPath);
    public string ConnectedExcelSummary { get => connectedExcelSummary; private set => Set(ref connectedExcelSummary, value); }

    public string ChatLinkInput { get => chatLinkInput; set => Set(ref chatLinkInput, value ?? ""); }
    public string ChatLinkStatus { get => chatLinkStatus; private set => Set(ref chatLinkStatus, value); }
    public bool HasChatLinkStatus => !string.IsNullOrWhiteSpace(chatLinkStatus);
    public bool HasSavedLinks => SavedLinks.Count > 0;

    public bool IsChatBrowserOpen
    {
        get => isChatBrowserOpen;
        set
        {
            if (Set(ref isChatBrowserOpen, value))
                Changed(nameof(ChatBrowserToggleLabel));
        }
    }
    public string ChatBrowserToggleLabel => IsChatBrowserOpen ? "Hide Browser" : "Browser";
    public string ChatBrowserUrl { get => chatBrowserUrl; set => Set(ref chatBrowserUrl, value ?? ""); }
    public string ChatBrowserStatus { get => chatBrowserStatus; internal set => Set(ref chatBrowserStatus, value); }

    public PendingDisambiguationState? PendingDisambiguation
    {
        get => pendingDisambiguation;
        private set
        {
            if (Set(ref pendingDisambiguation, value))
                Changed(nameof(HasPendingDisambiguation));
        }
    }
    public bool HasPendingDisambiguation => pendingDisambiguation != null;

    public PendingChatDocChoice? PendingChatDocChoice
    {
        get => pendingChatDocChoice;
        private set
        {
            if (Set(ref pendingChatDocChoice, value))
                Changed(nameof(HasPendingChatDocChoice));
        }
    }
    public bool HasPendingChatDocChoice => pendingChatDocChoice != null;

    public PendingExcelLockNotice? PendingExcelLockNotice
    {
        get => pendingExcelLockNotice;
        private set
        {
            if (Set(ref pendingExcelLockNotice, value))
                Changed(nameof(HasPendingExcelLockNotice));
        }
    }
    public bool HasPendingExcelLockNotice => pendingExcelLockNotice != null;

    public bool HasSavedExcelOrBrowser => HasConnectedExcel || IsChatBrowserOpen;

    public ObservableCollection<ComplianceFindingViewModel> ChatInlineAlerts { get; } = [];
    public bool HasChatInlineAlerts => ChatInlineAlerts.Count > 0;

    internal async Task<string> CreateAndConnectExcelAsync(string rawName, string[]? headers = null, CancellationToken ct = default)
    {
        string name = rawName.Trim().Trim('"', '\'', '`', '.', '!', '?');
        if (string.IsNullOrWhiteSpace(name)) name = "Vendors.xlsx";
        if (!name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)) name += ".xlsx";

        if (BackendPost != null)
        {
            object payload = Path.IsPathFullyQualified(name)
                ? new { name = Path.GetFileName(name), path = name, headers }
                : new { name, headers };
            var json = await BackendPost("excel/create-blank", payload, ct).ConfigureAwait(true);
            string createdPath = json["path"]?.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(createdPath))
            {
                ConnectedExcelPath = createdPath;
                ExcelFilePath = createdPath;
                int colCount = json["headers"]?.AsArray().Count ?? 0;
                ConnectedExcelSummary = $"{colCount} cols · Ready";
                Feedback = $"Created & connected {Path.GetFileName(createdPath)}";
                return $"Created and connected **{Path.GetFileName(createdPath)}** ({colCount} columns) at `{createdPath}`. Open it anytime with **Open in Excel**, or type/drop details here to auto-fill rows.";
            }
        }
        return "Backend is still starting — wait a moment for it to connect, then try creating the Excel file again.";
    }

    internal async Task ConnectExcelFileAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        string full = Path.GetFullPath(path);
        if (!full.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            Feedback = "Please select an .xlsx Excel workbook.";
            return;
        }
        ConnectedExcelPath = full;
        ExcelFilePath = full;
        ConnectedExcelSummary = "Connecting…";
        if (BackendPost != null)
        {
            try
            {
                var json = await BackendPost("excel/inspect", new { path = full, use_llm = true }, ct).ConfigureAwait(true);
                int cols = json["columns"]?.AsArray().Count ?? 0;
                int rows = json["total_rows"]?.GetValue<int>() ?? 0;
                bool learned = json["learned_from_hindsight"]?.GetValue<bool>() == true;
                ConnectedExcelSummary = $"{cols} cols · {rows} rows" + (learned ? " · Hindsight mapped" : "");
                Feedback = $"Connected {Path.GetFileName(full)} ({cols} cols, {rows} rows).";
            }
            catch (Exception ex)
            {
                ConnectedExcelSummary = "Local file linked";
                Feedback = $"Connected {Path.GetFileName(full)} ({Storage.SecretGuard.Redact(ex.Message)})";
            }
        }
        else
        {
            ConnectedExcelSummary = "Local file linked (backend starting)";
        }
    }

    internal void DisconnectExcel()
    {
        ConnectedExcelPath = "";
        ConnectedExcelSummary = "";
        PendingExcelLockNotice = null;
        Feedback = "Excel sheet disconnected.";
    }

    internal void OpenConnectedExcel(string? overridePath = null)
    {
        string target = string.IsNullOrWhiteSpace(overridePath) ? ConnectedExcelPath : overridePath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            Feedback = "Excel file not found on disk.";
            return;
        }
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Feedback = $"Could not open Excel: {Storage.SecretGuard.Redact(ex.Message)}"; }
    }

    internal void OpenUrlInChatBrowser(string rawUrl, bool autoFill = false)
    {
        string trimmed = (rawUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = (trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                       trimmed.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                ? "http://" : "https://") + trimmed;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            ChatLinkStatus = "Enter a valid http:// or https:// URL.";
            Changed(nameof(HasChatLinkStatus));
            return;
        }

        ChatBrowserUrl = uri.AbsoluteUri;
        AutopilotUrlInput = uri.AbsoluteUri;
        thread.RecordUrl(uri.AbsoluteUri, uri.AbsoluteUri.Contains("docs.google.com/forms", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.Contains("kyc", StringComparison.OrdinalIgnoreCase));
        IsChatBrowserOpen = true;
        ChatLinkStatus = $"Opened {uri.Host} inside built-in browser.";
        Changed(nameof(HasChatLinkStatus));
        ChatBrowserOpenRequested?.Invoke(uri.AbsoluteUri, autoFill);
    }

    internal void SaveChatLink(string? rawUrl, string? label = null)
    {
        string target = string.IsNullOrWhiteSpace(rawUrl) ? ChatLinkInput : rawUrl;
        if (string.IsNullOrWhiteSpace(target)) return;
        string prev = AutopilotUrlInput;
        AutopilotUrlInput = target.Trim();
        ChangeLinks(label);
        ChatLinkStatus = AutopilotStatusText;
        Changed(nameof(HasChatLinkStatus));
        Changed(nameof(HasSavedLinks));
        if (string.IsNullOrWhiteSpace(ChatBrowserUrl)) AutopilotUrlInput = prev;
    }

    internal void RemoveChatLink(SavedLink link)
    {
        ChangeLinks(null, link);
        ChatLinkStatus = AutopilotStatusText;
        Changed(nameof(HasChatLinkStatus));
        Changed(nameof(HasSavedLinks));
    }

    internal static bool IsExplicitExcelIntent(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (Regex.IsMatch(text, @"(?i)\b(?:excel|xlsx|spreadsheet|workbook)\b"))
            return true;
        if (Regex.IsMatch(text, @"(?i)\b(?:this|the|my|connected|new|blank|vendor|vendors|master|contact|contacts)\s+sheet\b"))
            return true;
        if (Regex.IsMatch(text, @"(?i)\bsheet\s+(?:called|named)\b"))
            return true;
        if (Regex.IsMatch(text, @"(?i)\b(?:to|in|into)\s+sheet\b"))
            return true;
        return false;
    }

    internal static bool HasContactDetails(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Regex.IsMatch(text, @"(?i)(?:@|\b\d{10,15}\b|\b[0-9]{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9]\b|\b[A-Z]{4}0[A-Z0-9]{6}\b|\b(?:gstin|ifsc|bank\s+account|acct|a/c)\b\s*[:\-]?\s*[A-Z0-9]{5,})");
    }

    internal async Task<string?> TryHandleChatFirstCommandAsync(
        string trimmed,
        RunItem run,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(trimmed)) return null;

        bool isExcelIntent = IsExplicitExcelIntent(trimmed);

        // 1. Active Multi-Person Hindsight Disambiguation narrowing loop!
        if (pendingDisambiguation != null)
        {
            if (Regex.IsMatch(trimmed, @"(?i)^(?:cancel|stop|never ?mind|forget it)[.!]*$"))
            {
                PendingDisambiguation = null;
                return "Cancelled lookup. Nothing was filled.";
            }

            // If user starts a completely new explicit Excel command while disambiguation is pending, clear and process it.
            if (!isExcelIntent || !Regex.IsMatch(trimmed, @"(?i)^(?:create|make|remember\s+and\s+add|save\s+(?:in|to)\s+hindsight|add\s+to\s+excel|fill\s+this\s+(?:connected\s+)?excel)"))
            {
                var narrowed = HindsightClient.NarrowEntities(pendingDisambiguation.Candidates, trimmed);
                if (narrowed.Kind == DisambiguationKind.SingleMatch && narrowed.ExactMatch != null)
                {
                    var target = pendingDisambiguation.TargetAction;
                    PendingDisambiguation = null;
                    return await ExecuteEntityFillAsync(narrowed.ExactMatch, target, run, cancellation).ConfigureAwait(true);
                }
                if (narrowed.Kind == DisambiguationKind.NeedsDisambiguation)
                {
                    PendingDisambiguation = pendingDisambiguation with
                    {
                        Candidates = narrowed.Candidates,
                        TurnsAsked = pendingDisambiguation.TurnsAsked + 1
                    };
                    return narrowed.Question;
                }
                var fallbackPrompt = HindsightClient.NarrowEntities(pendingDisambiguation.Candidates,
                    pendingDisambiguation.Candidates[0].FullName.Split(' ')[0]);
                return $"That didn't match any of the remaining {pendingDisambiguation.Candidates.Count} candidates. {fallbackPrompt.Question}";
            }
            PendingDisambiguation = null;
        }

        // 2. Explicit external Chrome request ("open in Chrome" / "open in my browser")
        bool explicitExternalChrome = Regex.IsMatch(trimmed, @"(?i)\b(?:in\s+(?:my\s+)?(?:external\s+)?browser|in\s+(?:google\s+)?chrome|outside\s+app)\b");
        if (!isExcelIntent && explicitExternalChrome && TryExtractUrl(trimmed, out string extUrl))
        {
            ExternalChromeRouteRequested?.Invoke(extUrl);
            if (ExternalChromeRouteRequested == null)
                _ = OpenInChromeFallbackAsync(extUrl);
            return $"Opening {extUrl} in external Chrome (CDP fallback).";
        }

        // 3. Default URL paste / "open <url>" / "fill <url>" -> INBUILT WebView2 right pane!
        // When running headless unit tests with no UI browser attached, fall through to legacy ChromeFormAutopilot tests.
        if (!isExcelIntent && !explicitExternalChrome && (ChatBrowserOpenRequested != null || IsChatBrowserOpen) &&
            TryExtractUrl(trimmed, out string inAppUrl) &&
            (trimmed.Equals(inAppUrl, StringComparison.OrdinalIgnoreCase) ||
             Regex.IsMatch(trimmed, @"(?i)^(?:please\s+)?(?:open|go\s+to|visit|load|browse|fill|auto-?fill|complete)\b")))
        {
            bool wantsFill = Regex.IsMatch(trimmed, @"(?i)\b(?:fill|auto-?fill|complete)\b");
            OpenUrlInChatBrowser(inAppUrl, autoFill: wantsFill);
            return wantsFill
                ? $"Opened {inAppUrl} in the built-in browser and triggered Auto-Fill (Submit stays manual)."
                : $"Opened {inAppUrl} inside the built-in browser. Click **Auto-Fill Page** or tell me whose details to fill.";
        }

        // 4. Create a new Excel sheet from natural Chat — WITH optional inline single or multi-vendor add!
        //    e.g. "Create an excel sheet called Vendors_Master.xlsx and add these 3 vendors: 1. ... 2. ... 3. ..."
        var createXl = Regex.Match(trimmed,
            @"(?is)^(?:please\s+)?(?:create|make|new|start)\s+(?:an?\s+)?(?:new\s+)?excel(?:\s+(?:sheet|file|workbook|table))?(?:\s+(?:called|named)\s+['""]?(?<name>[^'""\r\n:,]+?(?:\.xlsx)?)['""]?|\s+for\s+(?<topic>[^'""\r\n:,]+?))?(?:\s*(?:,?\s*and\s+(?:add|insert|put|fill|save|append|populate|include)\b(?<addclause>.*))?[.!]?)$");
        if (createXl.Success)
        {
            string rawName = createXl.Groups["name"].Value.Trim();
            string topic = createXl.Groups["topic"].Value.Trim();
            string addClause = createXl.Groups["addclause"].Value.Trim();

            // Clean trailing words from topic when followed by "and add..."
            rawName = Regex.Replace(rawName, @"(?i)\s+(?:and|with|then)\s*$", "").Trim();
            topic = Regex.Replace(topic, @"(?i)\s+(?:and|with|then)\s*$", "").Trim();

            if (string.IsNullOrWhiteSpace(rawName))
            {
                rawName = string.IsNullOrWhiteSpace(topic)
                    ? "Vendors.xlsx"
                    : Regex.Replace(topic, @"[^A-Za-z0-9]+", "_").Trim('_') + ".xlsx";
            }
            string[]? headers = topic.Contains("student", StringComparison.OrdinalIgnoreCase)
                ? ["Full Name", "Phone", "Email", "City", "College"]
                : null;
            string createMsg = await CreateAndConnectExcelAsync(rawName, headers, cancellation).ConfigureAwait(true);

            if (!string.IsNullOrWhiteSpace(addClause) && HasConnectedExcel)
            {
                string payload = StripLeadingExcelAddClause(addClause);
                var entries = SplitVendorEntries(payload);
                var parsedRows = entries
                    .Select(ExtractNaturalEntityFields)
                    .Where(d => d.Count >= 2)
                    .ToList();

                if (parsedRows.Count > 0)
                {
                    bool savedAnyCloud = await RetainBatchProfilesAsync(parsedRows, cancellation).ConfigureAwait(true);
                    string batchMsg = await WriteBatchToConnectedExcelAsync(parsedRows, cancellation).ConfigureAwait(true);
                    string memNote = hindsightClient != null && !ColdRunEnabled
                        ? $" Retained {parsedRows.Count} profile(s) in {Destination(savedAnyCloud)}."
                        : "";
                    return $"{createMsg} {batchMsg}{memNote}";
                }

                // Also support "Create an excel sheet called X.xlsx and fill it with all saved vendors / Rahul, Priya"
                if (hindsightClient != null && !HasContactDetails(addClause))
                {
                    var profiles = await hindsightClient.ListEntityProfilesAsync(cancellation).ConfigureAwait(true);
                    if (profiles.Count > 0)
                    {
                        var (matched, unmatched) = HindsightClient.FindMatchingEntities(profiles, addClause);
                        if (matched.Count > 0)
                        {
                            var rows = matched.Select(p => p.ToFieldDictionary()).ToList();
                            string batchMsg = await WriteBatchToConnectedExcelAsync(rows, cancellation).ConfigureAwait(true);
                            string miss = unmatched.Count > 0 ? $" Could not match: {string.Join(", ", unmatched)}." : "";
                            return $"{createMsg} {batchMsg}{miss}";
                        }
                    }
                }
            }

            return createMsg;
        }

        // 5. Excel-First Priority Routing (strictly BEFORE browser/Chrome autofill!)
        bool hasNewContactData = HasContactDetails(trimmed);
        bool excelWriteLead = Regex.IsMatch(trimmed,
            @"(?i)^(?:please\s+)?(?:remember(?:\s+(?:this|that|him|her|them|it))?\s+and\s+(?:add|save|put|log|record|insert|enter|fill|write)|save\s+(?:in|to)\s+(?:hindsight|memory)\s+and\s+(?:add|save|fill|write|put|insert)|add|save|put|log|record|insert|enter|fill|auto-?fill|populate|copy|write|append|use)\b");

        if (isExcelIntent && excelWriteLead)
        {
            if (!HasConnectedExcel)
                return "No Excel sheet is connected yet. Say *\"Create an excel sheet called Vendors.xlsx\"* or click **Connect Excel**.";

            // 5a. New contact data (single or multi-row, including "Remember and add to excel: ...")
            if (hasNewContactData)
            {
                string payload = StripExcelCommandPrefix(trimmed);
                var entries = SplitVendorEntries(payload);
                var parsedRows = entries
                    .Select(ExtractNaturalEntityFields)
                    .Where(d => d.Count >= 2)
                    .ToList();

                if (parsedRows.Count == 0)
                {
                    var single = ExtractNaturalEntityFields(payload);
                    if (single.Count >= 2) parsedRows.Add(single);
                }

                if (parsedRows.Count > 0)
                {
                    bool wantsRemember = Regex.IsMatch(trimmed, @"(?i)\b(?:remember|hindsight|memory|save)\b");
                    bool savedCloud = await RetainBatchProfilesAsync(parsedRows, cancellation).ConfigureAwait(true);
                    string batchMsg = await WriteBatchToConnectedExcelAsync(parsedRows, cancellation).ConfigureAwait(true);
                    if (wantsRemember && hindsightClient != null && !ColdRunEnabled)
                    {
                        if (parsedRows.Count == 1)
                        {
                            string display = parsedRows[0].GetValueOrDefault("full_name") ?? parsedRows[0].GetValueOrDefault("company_legal_name") ?? "vendor";
                            string compNote = parsedRows[0].TryGetValue("company_legal_name", out var comp) && parsedRows[0].ContainsKey("full_name") ? $" ({comp})" : "";
                            string excelSuffix = Regex.Replace(batchMsg, @"^Saved\s+\*\*[^*]+\*\*\s+to\s+", "added to ");
                            return $"Saved **{display}**{compNote} to {Destination(savedCloud)} and {excelSuffix}";
                        }
                        return $"Saved {parsedRows.Count} vendor profile(s) to {Destination(savedCloud)}. {batchMsg}";
                    }
                    return batchMsg;
                }
            }

            // 5b. Fill connected Excel from saved Hindsight profiles (bulk "all saved", multiple named people, or single disambiguation!)
            if (hindsightClient != null)
            {
                var profiles = await hindsightClient.ListEntityProfilesAsync(cancellation).ConfigureAwait(true);
                bool isBulkAll = HindsightClient.IsBulkAllSavedRequest(trimmed);
                bool mentionsMultipleOrSaved = isBulkAll ||
                    Regex.IsMatch(trimmed, @"(?i)\b(?:same\s+vendor|you\s+saved|saved\s+(?:for|vendors?|contacts?|profiles?|details?)|from\s+hindsight|from\s+memory|copy\b)\b") ||
                    Regex.IsMatch(trimmed, @",\s*(?:and\s+)?[A-Z][a-z]+");

                if (profiles.Count > 0 && mentionsMultipleOrSaved)
                {
                    var (matched, unmatched) = HindsightClient.FindMatchingEntities(profiles, trimmed);
                    if (matched.Count > 0)
                    {
                        var rows = matched.Select(p => p.ToFieldDictionary()).ToList();
                        string batchMsg = await WriteBatchToConnectedExcelAsync(rows, cancellation).ConfigureAwait(true);
                        string miss = unmatched.Count > 0 ? $" Could not match: {string.Join(", ", unmatched)}." : "";
                        return batchMsg + miss;
                    }
                    if (isBulkAll)
                        return "No saved vendor profiles found in Hindsight yet.";
                }

                if (profiles.Count > 0)
                {
                    var narrowed = HindsightClient.NarrowEntities(profiles, trimmed);
                    if (narrowed.Kind == DisambiguationKind.SingleMatch && narrowed.ExactMatch != null)
                        return await ExecuteEntityFillAsync(narrowed.ExactMatch, "excel", run, cancellation).ConfigureAwait(true);
                    if (narrowed.Kind == DisambiguationKind.NeedsDisambiguation)
                    {
                        PendingDisambiguation = new PendingDisambiguationState(trimmed, "excel", narrowed.Candidates);
                        return narrowed.Question;
                    }
                    return narrowed.Question;
                }

                return "No saved vendor profiles found in Hindsight yet. Share vendor details or drop a PDF/photo first.";
            }
        }

        // 5c. Catch standalone "Remember and add to excel: ..." or raw info when Excel is connected and browser is closed
        if (hasNewContactData && HasConnectedExcel && !IsChatBrowserOpen &&
            (isExcelIntent || Regex.IsMatch(trimmed, @"(?i)^(?:please\s+)?(?:remember|add|save|put|log|record|insert|enter|fill|append|write)\b")))
        {
            string payload = StripExcelCommandPrefix(trimmed);
            var entries = SplitVendorEntries(payload);
            var parsedRows = entries
                .Select(ExtractNaturalEntityFields)
                .Where(d => d.Count >= 2)
                .ToList();
            if (parsedRows.Count > 0)
            {
                bool savedCloud = await RetainBatchProfilesAsync(parsedRows, cancellation).ConfigureAwait(true);
                string batchMsg = await WriteBatchToConnectedExcelAsync(parsedRows, cancellation).ConfigureAwait(true);
                if (hindsightClient != null && !ColdRunEnabled && parsedRows.Count == 1)
                {
                    string display = parsedRows[0].GetValueOrDefault("full_name") ?? parsedRows[0].GetValueOrDefault("company_legal_name") ?? "vendor";
                    string compNote = parsedRows[0].TryGetValue("company_legal_name", out var comp) && parsedRows[0].ContainsKey("full_name") ? $" ({comp})" : "";
                    string excelSuffix = Regex.Replace(batchMsg, @"^Saved\s+\*\*[^*]+\*\*\s+to\s+", "added to ");
                    return $"Saved **{display}**{compNote} to {Destination(savedCloud)} and {excelSuffix}";
                }
                return batchMsg;
            }
        }

        // 6. Fill from Hindsight memory with Multi-Person Disambiguation (browser / auto targets)
        bool isLookupFillVerb = Regex.IsMatch(trimmed, @"(?i)^(?:please\s+)?(?:fill|auto-?fill|put|insert|add|use)\b");
        bool mentionsFillTarget = Regex.IsMatch(trimmed, @"(?i)\b(?:excel|sheet|xlsx|form|website|page|browser|details|detail|info|information|record|profile)\b");

        if (isLookupFillVerb && !hasNewContactData && mentionsFillTarget && hindsightClient != null)
        {
            string targetAction = DetermineTargetAction(trimmed);
            var profiles = await hindsightClient.ListEntityProfilesAsync(cancellation).ConfigureAwait(true);
            if (profiles.Count > 0)
            {
                var narrowed = HindsightClient.NarrowEntities(profiles, trimmed);
                if (narrowed.Kind == DisambiguationKind.SingleMatch && narrowed.ExactMatch != null)
                    return await ExecuteEntityFillAsync(narrowed.ExactMatch, targetAction, run, cancellation).ConfigureAwait(true);
                if (narrowed.Kind == DisambiguationKind.NeedsDisambiguation)
                {
                    PendingDisambiguation = new PendingDisambiguationState(trimmed, targetAction, narrowed.Candidates);
                    return narrowed.Question;
                }
                if (Regex.IsMatch(trimmed, @"(?i)\b(?:details|info|information|'s|vendor from|person from)\b"))
                    return narrowed.Question;
            }
        }

        // 7. Type/speak raw natural info -> auto-arrange -> save to Hindsight + browser (or Excel if connected)
        if (hasNewContactData && Regex.IsMatch(trimmed, @"(?i)^(?:please\s+)?(?:remember|add|save|put|log|record|insert|enter|fill)\b"))
        {
            string payload = StripExcelCommandPrefix(trimmed);
            var parsed = ExtractNaturalEntityFields(payload);
            if (parsed.Count >= 2)
            {
                if (hindsightClient != null && !ColdRunEnabled)
                {
                    var entity = VendorEntityProfile.FromDictionary(parsed);
                    await hindsightClient.RetainEntityProfileAsync(entity, cancellation).ConfigureAwait(true);
                    await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);
                }

                string targetAction = DetermineTargetAction(trimmed);
                if (targetAction == "excel" && HasConnectedExcel)
                    return await WriteFieldsToConnectedExcelAsync(parsed, cancellation).ConfigureAwait(true);
                if (targetAction == "browser" && IsChatBrowserOpen && ChatBrowserFillDelegate != null)
                {
                    int filled = await ChatBrowserFillDelegate(parsed, []).ConfigureAwait(true);
                    return $"Filled {filled} field(s) on the open webpage. Please review before submitting.";
                }
                if (HasConnectedExcel && !IsChatBrowserOpen)
                    return await WriteFieldsToConnectedExcelAsync(parsed, cancellation).ConfigureAwait(true);
                if (!HasConnectedExcel && IsChatBrowserOpen && ChatBrowserFillDelegate != null)
                {
                    int filled = await ChatBrowserFillDelegate(parsed, []).ConfigureAwait(true);
                    return $"Filled {filled} field(s) on the open webpage. Please review before submitting.";
                }
                return $"Saved **{parsed.GetValueOrDefault("full_name") ?? parsed.GetValueOrDefault("company_legal_name") ?? "record"}** to Hindsight. Connect an Excel file or open a webpage to auto-fill it.";
            }
        }

        return null;
    }

    private async Task<bool> RetainBatchProfilesAsync(
        IReadOnlyList<Dictionary<string, string>> parsedRows,
        CancellationToken cancellation)
    {
        if (hindsightClient == null || ColdRunEnabled || parsedRows.Count == 0) return false;
        bool anyCloud = false;
        foreach (var parsed in parsedRows)
        {
            var entity = VendorEntityProfile.FromDictionary(parsed);
            bool synced = await hindsightClient.RetainEntityProfileAsync(entity, cancellation).ConfigureAwait(true);
            anyCloud |= synced;
        }
        await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);
        return anyCloud;
    }

    private static string StripLeadingExcelAddClause(string clause)
    {
        string s = clause.Trim();
        int colon = s.IndexOf(':');
        if (colon >= 0 && colon < 80)
        {
            string head = s[..colon].Trim();
            if (Regex.IsMatch(head, @"(?i)^(?:these|this|the|my|following|below|vendor|vendors|supplier|suppliers|contact|contacts|row|rows|entries?|people|\d+|to|into|in|excel|sheet)\b"))
                return s[(colon + 1)..].Trim();
        }
        return Regex.Replace(s, @"(?i)^(?:these|the|following)?\s*(?:\d+\s+)?(?:vendors?|suppliers?|contacts?|rows?|entries?|details?)\s*[:\-]?\s*", "").Trim();
    }

    private static string StripExcelCommandPrefix(string text)
    {
        string s = text.Trim();
        // Strip explicit action-prefix ending with ":" (e.g. "Remember and add to excel: ...")
        var colonPrefix = Regex.Match(s,
            @"(?is)^(?:please\s+)?(?:remember(?:\s+(?:this|that|him|her|them|it))?\s+(?:and\s+)?(?:add|save|put|log|record|insert|enter|fill|write)|save\s+(?:in|to)\s+(?:hindsight|memory)\s+(?:and\s+)?(?:add|save|fill|write|put|insert)|(?:add|save|put|log|record|insert|enter|fill|append|write|populate))[^:\r\n]{0,80}?:\s*(?<rest>.+)$");
        if (colonPrefix.Success)
        {
            string head = s[..(s.Length - colonPrefix.Groups["rest"].Value.Length - 1)].Trim();
            if (!Regex.IsMatch(head, @"(?i)\b(?:name|company|phone|email|gstin|pan|bank|ifsc|city|address)\s*$"))
                return colonPrefix.Groups["rest"].Value.Trim();
        }
        // Strip simple verb prefix without colon
        s = Regex.Replace(s,
            @"(?i)^(?:please\s+)?(?:remember\s+(?:this\s+|that\s+)?and\s+(?:add|save|put|fill|write)|save\s+(?:in|to)\s+(?:hindsight|memory)\s+and\s+(?:add|save|fill|write)|add|save|put|log|record|insert|enter|fill|append|write)\s+(?:(?:this|these|the|following)\s+)?(?:\d+\s+)?(?:vendors?|suppliers?|contacts?|rows?|entries?)?\s*(?:(?:to|in|into)\s+(?:(?:this|the|my|connected)\s+)?(?:excel|sheet|xlsx|spreadsheet|workbook)\s*)?[:\-]?\s*",
            "").Trim();
        return s;
    }

    internal static IReadOnlyList<string> SplitVendorEntries(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return [];
        string normalized = payload.ReplaceLineEndings("\n").Trim();

        // 1. Numbered list (inline OR multiline): requires item 1. and 2. (or 1) and 2))
        if (Regex.IsMatch(normalized, @"(?:^|[\s\n])1[.)]\s+") && Regex.IsMatch(normalized, @"(?:^|[\s\n])2[.)]\s+"))
        {
            var numbered = Regex.Split(normalized, @"(?:^|\n|\s+)(?=\d{1,2}[.)]\s+)")
                .Select(s => Regex.Replace(s.Trim(), @"^\d{1,2}[.)]\s*", "").Trim().TrimEnd(';'))
                .Where(s => s.Length >= 8)
                .ToList();
            if (numbered.Count >= 2) return numbered;
        }

        // 2. Multiline bullet list or multiline vendor records
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Regex.Replace(l.Trim(), @"^(?:[-*•]+|\d{1,2}[.)])\s*", "").Trim())
            .Where(l => l.Length >= 6)
            .ToList();
        if (lines.Count >= 2)
        {
            int contactLines = lines.Count(HasContactDetails);
            if (contactLines >= 2)
                return lines.Where(HasContactDetails).ToList();
        }

        // 3. Single entry (strip optional leading "1. " or bullet)
        string single = Regex.Replace(normalized, @"^(?:[-*•]+|\d{1,2}[.)])\s*", "").Trim();
        return single.Length > 0 ? [single] : [];
    }

    internal async Task<string> WriteBatchToConnectedExcelAsync(
        IReadOnlyList<Dictionary<string, string>> rows,
        CancellationToken ct = default)
    {
        if (!HasConnectedExcel)
            return "No Excel sheet is connected yet. Say *\"Create an excel sheet called Vendors.xlsx\"* or click **Connect Excel**.";
        if (BackendPost == null)
            return "Excel backend is still starting — try again in a moment.";
        if (rows.Count == 0)
            return "No vendor rows found to write.";

        if (rows.Count == 1)
            return await WriteFieldsToConnectedExcelAsync(rows[0], ct).ConfigureAwait(true);

        string targetPath = ConnectedExcelPath;
        var writtenIndices = new List<int>();
        var writtenNames = new List<string>();
        int totalCells = 0;
        int formulas = 0;
        int duplicates = 0;
        bool fallbackUsed = false;
        string lockedMsg = "";

        foreach (var rawFields in rows)
        {
            var row = SanitizeExcelRow(rawFields);
            if (row.Count == 0) continue;

            var json = await BackendPost("excel/fill", new
            {
                path = targetPath,
                row,
                mode = "append",
                allow_duplicate = false
            }, ct).ConfigureAwait(true);

            if (json["duplicate_detected"]?.GetValue<bool>() == true && json["ok"]?.GetValue<bool>() != true)
            {
                duplicates++;
                continue;
            }

            if (json["fallback_used"]?.GetValue<bool>() == true)
            {
                fallbackUsed = true;
                string copyPath = json["saved_path"]?.ToString() ?? targetPath;
                lockedMsg = json["locked_message"]?.ToString()
                    ?? $"Excel has {Path.GetFileName(ConnectedExcelPath)} open/locked — close Excel and click Retry, or open saved copy {Path.GetFileName(copyPath)}.";
                targetPath = copyPath;
                PendingExcelLockNotice = new PendingExcelLockNotice
                {
                    OriginalPath = ConnectedExcelPath,
                    SavedCopyPath = copyPath,
                    Message = lockedMsg,
                    Row = row
                };
            }

            int rowIdx = json["row_index"]?.GetValue<int>() ?? 0;
            writtenIndices.Add(rowIdx);
            writtenNames.Add(row.GetValueOrDefault("full_name") ?? row.GetValueOrDefault("company_legal_name") ?? $"row {rowIdx}");
            totalCells += json["cells_written"]?.GetValue<int>() ?? 0;
            formulas = Math.Max(formulas, json["formulas_preserved"]?.GetValue<int>() ?? 0);
        }

        if (!fallbackUsed) PendingExcelLockNotice = null;
        string fileLabel = Path.GetFileName(targetPath);
        string dupNote = duplicates > 0 ? $" Skipped {duplicates} duplicate GSTIN row(s)." : "";
        string lockNote = fallbackUsed ? $" ({lockedMsg})" : "";
        string rowRange = writtenIndices.Count > 0 ? $"row(s) {string.Join(", ", writtenIndices)}" : "0 rows";
        string names = writtenNames.Count > 0 ? $": {string.Join(", ", writtenNames)}" : "";
        return $"Added **{writtenIndices.Count}** row(s) to **{fileLabel}** ({rowRange}{names}; {totalCells} cells, {formulas} formula(s) preserved).{dupNote}{lockNote}";
    }

    private Dictionary<string, string> SanitizeExcelRow(IReadOnlyDictionary<string, string> fields)
    {
        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in fields)
        {
            if (string.IsNullOrWhiteSpace(kv.Value) || ContainsSessionSecret(kv.Value) || EntryContent.LooksSecret(kv.Value))
                continue;
            string excelKey = kv.Key == "registered_address" ? "address" : kv.Key;
            row[excelKey] = kv.Value.Trim();
        }
        return row;
    }

    internal async Task HandleChatFileDropAsync(string filePath, string? hint = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".xlsx")
        {
            await ConnectExcelFileAsync(filePath, ct).ConfigureAwait(true);
            AppendAssistantNote($"Connected Excel workbook **{Path.GetFileName(filePath)}** ({ConnectedExcelSummary}). Type details, drop a PDF/photo, or ask to fill from Hindsight.");
            return;
        }
        if (ext is not (".pdf" or ".png" or ".jpg" or ".jpeg"))
        {
            AppendAssistantNote($"Unsupported file '{Path.GetFileName(filePath)}'. Drop a `.pdf`, `.png`, `.jpg`, or `.xlsx` file.");
            return;
        }

        // Extract fields via backend (pdfplumber + rapidocr-onnxruntime + qwen3:8b) or local PDF fallback
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var alerts = new List<ComplianceFindingViewModel>();
        string engine = "local";
        if (BackendPostForm != null)
        {
            try
            {
                using var form = new MultipartFormDataContent();
                await using var fs = File.OpenRead(filePath);
                using var content = new StreamContent(fs);
                form.Add(content, "file", Path.GetFileName(filePath));
                form.Add(new StringContent("true"), "use_llm");
                var json = await BackendPostForm("extract-document", form, ct).ConfigureAwait(true);
                engine = json["engine"]?.ToString() ?? "backend";
                if (json["fields"] is JsonObject fo)
                    foreach (var kv in fo)
                        if (kv.Value?.ToString() is { Length: > 0 } val) fields[kv.Key] = val;
                if (json["compliance_alerts"] is JsonArray aa)
                {
                    foreach (var node in aa)
                    {
                        if (node == null) continue;
                        string sev = node["severity"]?.ToString() ?? "verified";
                        alerts.Add(new ComplianceFindingViewModel
                        {
                            Severity = sev switch { "high_risk" => ComplianceSeverity.HighRisk, "warning" => ComplianceSeverity.Warning, _ => ComplianceSeverity.Verified },
                            Code = node["code"]?.ToString() ?? "",
                            Title = node["title"]?.ToString() ?? "",
                            Detail = node["detail"]?.ToString() ?? "",
                            FieldKey = node["field"]?.ToString() ?? ""
                        });
                    }
                }
            }
            catch { }
        }
        if (fields.Count == 0 && ext == ".pdf")
        {
            var local = ComplianceGuard.ParseSupplierPdf(filePath, hindsightClient?.GetCachedItems() ?? []);
            foreach (var kv in local.Fields) fields[kv.Key] = kv.Value;
            foreach (var f in local.Findings)
                alerts.Add(new ComplianceFindingViewModel { Severity = f.Severity, Code = f.Code, Title = f.Title, Detail = f.Detail, FieldKey = f.FieldKey, PriorSource = f.PriorSource, RequiresAcknowledgement = f.RequiresAcknowledgement });
            engine = "local-pdf";
        }

        // Update inline alerts
        ChatInlineAlerts.Clear();
        foreach (var a in alerts) ChatInlineAlerts.Add(a);
        Changed(nameof(HasChatInlineAlerts));

        // Save entity profile to Hindsight Cloud / Local Mirror
        if (hindsightClient != null && fields.Count > 0 && !ColdRunEnabled)
        {
            var profile = VendorEntityProfile.FromDictionary(fields, pdfPaths: [filePath]);
            await hindsightClient.RetainEntityProfileAsync(profile, ct).ConfigureAwait(true);
            await RefreshHindsightAfterTurnAsync().ConfigureAwait(false);
        }

        string lowerHint = (hint ?? "").ToLowerInvariant();
        bool hasExcel = HasConnectedExcel;
        bool hasWeb = IsChatBrowserOpen;
        bool sayExcel = lowerHint.Contains("excel") || lowerHint.Contains("sheet");
        bool sayWeb = lowerHint.Contains("web") || lowerHint.Contains("form") || lowerHint.Contains("site");

        if (fields.Count == 0)
        {
            AppendAssistantNote($"Read **{Path.GetFileName(filePath)}** ({engine}) — no structured vendor fields detected.");
            return;
        }

        if (sayExcel && hasExcel)
        {
            string msg = await WriteFieldsToConnectedExcelAsync(fields, ct).ConfigureAwait(true);
            AppendAssistantNote(msg);
            return;
        }
        if (sayWeb && hasWeb && ChatBrowserFillDelegate != null)
        {
            int n = await ChatBrowserFillDelegate(fields, [filePath]).ConfigureAwait(true);
            AppendAssistantNote($"Extracted via {engine} and filled **{n}** field(s) (+ attached PDF if matched) inside the built-in browser. Review before submitting.");
            return;
        }
        if (hasExcel && !hasWeb)
        {
            string msg = await WriteFieldsToConnectedExcelAsync(fields, ct).ConfigureAwait(true);
            AppendAssistantNote($"Extracted {fields.Count} field(s) from **{Path.GetFileName(filePath)}** ({engine}). {msg}");
            return;
        }
        if (!hasExcel && hasWeb && ChatBrowserFillDelegate != null)
        {
            int n = await ChatBrowserFillDelegate(fields, [filePath]).ConfigureAwait(true);
            AppendAssistantNote($"Extracted {fields.Count} field(s) from **{Path.GetFileName(filePath)}** ({engine}) and filled **{n}** field(s) on the open webpage. Review before submitting.");
            return;
        }

        // Both active (or neither active) -> show crisp 1-click inline choice card!
        PendingChatDocChoice = new PendingChatDocChoice
        {
            FileName = Path.GetFileName(filePath),
            FilePath = filePath,
            Fields = fields,
            Alerts = alerts,
            SummaryText = $"Extracted {fields.Count} field(s) from {Path.GetFileName(filePath)} ({engine}). Where should I fill them?"
        };
    }

    internal void DismissPendingDocChoice() => PendingChatDocChoice = null;

    internal async Task ExecutePendingDocChoiceAsync(string choice)
    {
        var pending = PendingChatDocChoice;
        if (pending == null) return;
        PendingChatDocChoice = null;

        var notes = new List<string>();
        if (choice is "excel" or "both")
        {
            if (HasConnectedExcel) notes.Add(await WriteFieldsToConnectedExcelAsync(pending.Fields).ConfigureAwait(true));
            else notes.Add("No Excel file connected — click Connect Excel or + New Excel.");
        }
        if (choice is "browser" or "both")
        {
            if (IsChatBrowserOpen && ChatBrowserFillDelegate != null)
            {
                int n = await ChatBrowserFillDelegate(pending.Fields, [pending.FilePath]).ConfigureAwait(true);
                notes.Add($"Filled {n} field(s) inside the built-in browser (Submit stays manual).");
            }
            else notes.Add("No webpage open in the built-in browser.");
        }
        AppendAssistantNote(string.Join(" ", notes));
    }

    internal async Task RetryPendingExcelLockAsync()
    {
        var notice = PendingExcelLockNotice;
        if (notice == null) return;
        PendingExcelLockNotice = null;
        ConnectedExcelPath = notice.OriginalPath;
        string msg = await WriteFieldsToConnectedExcelAsync(notice.Row).ConfigureAwait(true);
        AppendAssistantNote(msg);
    }

    internal async Task<string> WriteFieldsToConnectedExcelAsync(
        IReadOnlyDictionary<string, string> fields,
        CancellationToken ct = default)
    {
        if (!HasConnectedExcel)
            return "No Excel sheet is connected yet. Say *\"Create an excel sheet called Vendors.xlsx\"* or click **Connect Excel**.";
        if (BackendPost == null)
            return "Excel backend is still starting — try again in a moment.";

        var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in fields)
        {
            if (string.IsNullOrWhiteSpace(kv.Value) || ContainsSessionSecret(kv.Value) || EntryContent.LooksSecret(kv.Value))
                continue;
            string excelKey = kv.Key == "registered_address" ? "address" : kv.Key;
            row[excelKey] = kv.Value.Trim();
        }

        var json = await BackendPost("excel/fill", new
        {
            path = ConnectedExcelPath,
            row,
            mode = "append",
            allow_duplicate = false
        }, ct).ConfigureAwait(true);

        if (json["duplicate_detected"]?.GetValue<bool>() == true && json["ok"]?.GetValue<bool>() != true)
            return json["message"]?.ToString() ?? "Duplicate GSTIN detected — row skipped.";

        bool fallback = json["fallback_used"]?.GetValue<bool>() == true;
        string savedPath = json["saved_path"]?.ToString() ?? ConnectedExcelPath;
        int rowIdx = json["row_index"]?.GetValue<int>() ?? 0;
        int written = json["cells_written"]?.GetValue<int>() ?? 0;
        int formulas = json["formulas_preserved"]?.GetValue<int>() ?? 0;

        string name = row.GetValueOrDefault("full_name") ?? row.GetValueOrDefault("company_legal_name") ?? $"row {rowIdx}";
        if (fallback)
        {
            string lockedMsg = json["locked_message"]?.ToString()
                ?? $"Excel has {Path.GetFileName(ConnectedExcelPath)} open/locked — close Excel and click Retry, or open saved copy {Path.GetFileName(savedPath)}.";
            PendingExcelLockNotice = new PendingExcelLockNotice
            {
                OriginalPath = ConnectedExcelPath,
                SavedCopyPath = savedPath,
                Message = lockedMsg,
                Row = row
            };
            return lockedMsg;
        }

        PendingExcelLockNotice = null;
        return $"Saved **{name}** to **{Path.GetFileName(savedPath)}** (row {rowIdx}, {written} cells, {formulas} formula(s) preserved).";
    }

    private async Task<string> ExecuteEntityFillAsync(
        VendorEntityProfile profile,
        string targetAction,
        RunItem run,
        CancellationToken ct)
    {
        var fields = profile.ToFieldDictionary();
        // Run compliance/fraud checks before filling!
        var report = ComplianceGuard.Evaluate(fields, hindsightClient?.GetCachedItems() ?? [], ColdRunEnabled);
        ChatInlineAlerts.Clear();
        foreach (var f in report.Findings)
            ChatInlineAlerts.Add(new ComplianceFindingViewModel { Severity = f.Severity, Code = f.Code, Title = f.Title, Detail = f.Detail, FieldKey = f.FieldKey, PriorSource = f.PriorSource, RequiresAcknowledgement = f.RequiresAcknowledgement });
        Changed(nameof(HasChatInlineAlerts));

        var notes = new List<string>();
        bool doExcel = targetAction is "excel" or "both" || (targetAction == "auto" && HasConnectedExcel && !IsChatBrowserOpen);
        bool doBrowser = targetAction is "browser" or "both" || (targetAction == "auto" && IsChatBrowserOpen);

        if (doExcel && HasConnectedExcel)
            notes.Add(await WriteFieldsToConnectedExcelAsync(fields, ct).ConfigureAwait(true));
        if (doBrowser && IsChatBrowserOpen && ChatBrowserFillDelegate != null)
        {
            int filled = await ChatBrowserFillDelegate(fields, profile.PdfPaths ?? []).ConfigureAwait(true);
            notes.Add($"Filled {filled} field(s) for **{profile.DisplayName}** on the open webpage. Please review before submitting.");
        }
        if (!doExcel && !doBrowser)
        {
            notes.Add($"Matched **{profile.DisplayName}** ({profile.ShortDescriptor}) from Hindsight. Connect an Excel file or open a webpage to auto-fill.");
        }
        return string.Join(" ", notes);
    }

    private string DetermineTargetAction(string text)
    {
        bool excel = Regex.IsMatch(text, @"(?i)\b(?:excel|sheet|xlsx|spreadsheet|workbook)\b");
        bool web = Regex.IsMatch(text, @"(?i)\b(?:website|web\s*page|form|portal|browser|page)\b");
        if (excel && web) return "both";
        if (excel) return "excel";
        if (web) return "browser";
        return "auto";
    }

    internal static Dictionary<string, string> ExtractNaturalEntityFields(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return result;

        // Strip leading numbering/bullets and trailing sentence periods
        string cleaned = Regex.Replace(text.Trim(), @"^(?:[-*•]+|\d{1,2}[.)])\s*", "").Trim();
        // Lookahead boundary for next labeled field in space-separated OR comma-separated input
        const string nextFieldLookahead = @"(?=[,;\r\n]|$|\s+(?:full\s+name|primary\s+contact|contact\s+person|contact\s+name|name|company\s+legal\s+name|legal\s+name|company|vendor\s+name|vendor|firm|phone\s+number|phone|mobile|tel|ph|business\s+email|corporate\s+email|accounts\s+email|email|e-mail|gstin|gst\s+no|gst\s+number|gst|pan\s+no|pan\s+number|pan|bank\s+account\s+number|bank\s+account|account\s+number|account\s+no|account|acct|a/c|ifsc\s+code|ifsc|registered\s+address|office\s+address|address|city|location|to\s+my\s+excel|to\s+excel|in\s+excel|into\s+excel)\b\s*[:\-]?)";

        // Email
        var em = Regex.Match(cleaned, @"\b([A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,})\b");
        if (em.Success) result["email"] = em.Groups[1].Value.TrimEnd('.');

        // GSTIN
        var gs = Regex.Match(cleaned, @"\b([0-9]{2}[A-Za-z]{5}\d{4}[A-Za-z][A-Za-z0-9]Z[A-Za-z0-9])\b");
        if (gs.Success)
        {
            string g = gs.Groups[1].Value.ToUpperInvariant();
            result["gstin"] = g;
            result.TryAdd("pan", g.Substring(2, 10));
        }

        // PAN
        var pn = Regex.Match(cleaned, @"(?i)\bPAN(?:\s+(?:no\.?|number))?\s*[:\-]?\s*([A-Z]{5}\d{4}[A-Z])\b");
        if (pn.Success) result["pan"] = pn.Groups[1].Value.ToUpperInvariant();

        // IFSC
        var ifs = Regex.Match(cleaned, @"\b([A-Za-z]{4}0[A-Za-z0-9]{6})\b");
        if (ifs.Success) result["ifsc_code"] = ifs.Groups[1].Value.ToUpperInvariant();

        // Bank account (9-18 digits preceded by account/acct/bank/a/c) — parse BEFORE phone!
        string withoutAccount = cleaned;
        var ac = Regex.Match(cleaned, @"(?i)\b(?:bank\s+account(?:\s+(?:no\.?|number))?|account(?:\s+(?:no\.?|number))?|acct(?:\s+(?:no\.?|number))?|a/c(?:\s*(?:no\.?|number))?)\s*[:\-]?\s*(\d{9,18})\b");
        if (ac.Success)
        {
            result["bank_account_number"] = ac.Groups[1].Value;
            withoutAccount = cleaned.Remove(ac.Index, ac.Length);
        }

        // Phone (explicit keyword first, then standalone 10-digit Indian mobile / +91 phone)
        var phExplicit = Regex.Match(withoutAccount, @"(?i)\b(?:phone(?:\s+number)?|mobile(?:\s+number)?|tel|ph|contact(?:\s+no\.?)?)\s*[:\-]?\s*(\+?\d[\d\s\-]{8,14}\d)\b");
        if (phExplicit.Success)
        {
            string digitsOnly = Regex.Replace(phExplicit.Groups[1].Value, @"\D+", "");
            if (digitsOnly.Length is >= 10 and <= 13)
                result["phone"] = phExplicit.Groups[1].Value.Trim();
        }
        else
        {
            var phBare = Regex.Match(withoutAccount, @"(?<!\d)(\+?91[\s\-]?[6-9]\d{9}|[6-9]\d{9})(?!\d)");
            if (phBare.Success)
                result["phone"] = phBare.Groups[1].Value.Trim();
        }

        // Name (explicit "Name ..." / "Full Name: ..." / "Primary Contact: ..." first)
        var nmExplicit = Regex.Match(cleaned,
            @"(?i)\b(?:full\s+name|primary\s+contact|contact\s+person|contact\s+name|name)\s*[:\-]?\s*(?<name>[A-Z][A-Za-z.\-]*(?:\s+[A-Z][A-Za-z.\-]*){0,3}?)" + nextFieldLookahead);
        if (nmExplicit.Success)
        {
            string candidate = nmExplicit.Groups["name"].Value.Trim(' ', ',', ';', '.');
            if (candidate.Length >= 2 && !Regex.IsMatch(candidate, @"(?i)^(?:company|vendor|phone|email|gstin|pan|city|ifsc|bank|account|address)$"))
                result["full_name"] = candidate;
        }
        if (!result.ContainsKey("full_name"))
        {
            // Name from leading verb ("Add Ravi Kumar, phone ...") or unlabeled numbered entry ("Rahul Sharma, VayuCloud, ...")
            var nmVerb = Regex.Match(cleaned,
                @"(?i)^(?:please\s+)?(?:add|save|put|log|record|insert|enter)\s+(?:vendor\s+|person\s+|contact\s+)?(?<name>[A-Z][a-z]+(?:\s+[A-Z][a-z]+){0,2})(?=[,\s]+(?:company|vendor|phone|mobile|email|gstin|pan|city|ifsc|account|bank|address|to\b|$))");
            if (nmVerb.Success)
                result["full_name"] = nmVerb.Groups["name"].Value.Trim();
            else
            {
                var nmBare = Regex.Match(cleaned,
                    @"^(?<name>[A-Z][a-z]+(?:\s+[A-Z][a-z]+){1,2})\s*[,;]");
                if (nmBare.Success && !Regex.IsMatch(nmBare.Groups["name"].Value, @"(?i)\b(?:Pvt|Ltd|LLP|Inc|Corp|Private|Limited|Technologies|Solutions|Systems|Cloud|Labs)\b"))
                    result["full_name"] = nmBare.Groups["name"].Value.Trim();
            }
        }

        // Company
        var co = Regex.Match(cleaned,
            @"(?i)\b(?:company\s+legal\s+name|legal\s+name|vendor\s+name|company|vendor|firm)\s*[:\-]?\s*(?<comp>[A-Z][A-Za-z0-9 &.\-'()]{1,60}?)" + nextFieldLookahead);
        if (co.Success)
        {
            string comp = co.Groups["comp"].Value.Trim(' ', ',', ';');
            if (comp.Length >= 2 && !Regex.IsMatch(comp, @"(?i)^(?:details?|info|profile|record|saved)$"))
                result["company_legal_name"] = comp;
        }

        // Address (explicit label)
        var ad = Regex.Match(cleaned,
            @"(?i)\b(?:registered\s+address|office\s+address|address)\s*[:\-]?\s*(?<addr>[A-Za-z0-9 ,./\-#]{3,120}?)(?=[;\r\n]|$|\s+(?:phone\s+number|phone|mobile|email|gstin|pan|bank\s+account|account|acct|ifsc|city|to\s+my\s+excel|to\s+excel)\b\s*[:\-]?)");
        if (ad.Success)
        {
            string addr = ad.Groups["addr"].Value.Trim(' ', ',', ';', '.');
            if (addr.Length >= 3) result["address"] = addr;
        }

        // City (explicit "City ..." label first, then known Indian city fallback)
        var ctLabel = Regex.Match(cleaned,
            @"(?i)\b(?:city|location)\s*[:\-]?\s*(?<city>[A-Z][A-Za-z ]{1,30}?)" + nextFieldLookahead);
        if (ctLabel.Success)
        {
            string cityVal = ctLabel.Groups["city"].Value.Trim(' ', ',', ';', '.');
            if (cityVal.Length >= 2)
            {
                result["city"] = cityVal;
                result.TryAdd("address", cityVal);
            }
        }
        else
        {
            var ct = Regex.Match(cleaned, @"(?i)(?:,\s*|\bin\s+)(Hyderabad|Bengaluru|Bangalore|Mumbai|Delhi|New\s+Delhi|Chennai|Pune|Kolkata|Noida|Gurugram|Gurgaon|Ahmedabad|Jaipur|Kochi|Coimbatore|Indore|Surat|Lucknow)\b");
            if (ct.Success)
            {
                result["city"] = ct.Groups[1].Value.Trim();
                result.TryAdd("address", ct.Groups[1].Value.Trim());
            }
        }

        return result;
    }

    private void AppendAssistantNote(string text)
    {
        DispatchUi(() =>
        {
            thread.Messages.Add(new Message("VendorSync AI", text));
            Feedback = "";
        });
    }
}
