using System.Text.Json;
using VendorSyncAI.Core;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed record HindsightToolEvidence(string Target, string Operation, string Detail)
    : VerificationEvidence(Operation, Target);

/// <summary>
/// Exposes compact, flat Hindsight Cloud memory and Chrome profile/form tools to ALL providers
/// (including local Ollama qwen3:8b, Gemini, Grok, and OpenAI / gpt-6-luna) without going through
/// <see cref="DesktopWindowNavigation"/>.
/// </summary>
internal sealed class HindsightTools : IToolRegistry
{
    public const string MemoryScope = "hindsight://builtin";
    public const string BrowserScope = "chrome://direct";

    private static readonly ToolSchema SaveMemorySchema = new(
        "hindsight.save_memory",
        "hindsight_save_memory",
        "Save a non-secret fact, user name, or rule to Hindsight Cloud memory (tagged with this chat).",
        """{"type":"object","properties":{"key":{"type":"string"},"value":{"type":"string"},"category":{"type":"string"}},"required":["key","value"],"additionalProperties":false}""",
        "native-functions",
        FeedbackBytes: 2048,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema RecallMemorySchema = new(
        "hindsight.recall_memory",
        "hindsight_recall_memory",
        "Search Hindsight Cloud memory across all chats for saved facts, user name, rules, or preferences.",
        """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}""",
        "native-functions",
        FeedbackBytes: 4096,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema SetChromeProfileSchema = new(
        "hindsight.set_chrome_profile",
        "hindsight_set_chrome_profile",
        "Resolve a Chrome profile name from Local State and save it as preferred_chrome_profile in Hindsight.",
        """{"type":"object","properties":{"profile_name":{"type":"string"}},"required":["profile_name"],"additionalProperties":false}""",
        "native-functions",
        FeedbackBytes: 2048,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema SetPreferenceSchema = new(
        "hindsight.set_preference",
        "hindsight_set_preference",
        "Save a Hindsight preference (e.g. key='auto_save_all_turns', value='true') tagged with this chat.",
        """{"type":"object","properties":{"key":{"type":"string"},"value":{"type":"string"}},"required":["key","value"],"additionalProperties":false}""",
        "native-functions",
        FeedbackBytes: 2048,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema ChromeOpenAndFillSchema = new(
        "chrome.open_and_fill",
        "chrome_open_and_fill",
        "Open a URL (or last_form_url if omitted) in a Chrome profile from Local State and optionally inspect/fill a form without submitting.",
        """{"type":"object","properties":{"url":{"type":"string"},"profile_name":{"type":"string"},"action":{"type":"string"}},"additionalProperties":false}""",
        "native-functions",
        FeedbackBytes: 4096,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema ListProfilesSchema = new(
        "chrome.list_profiles", "chrome_list_profiles",
        "Read Chrome Local State now and list display names and profile directories only.",
        """{"type":"object","properties":{},"additionalProperties":false}""",
        FeedbackBytes: 4096, AllowRepeatedExecution: true);

    private static readonly ToolSchema InspectActiveTabSchema = new(
        "chrome.inspect_active_tab",
        "chrome_inspect_active_tab",
        "Inspect the active visible Chrome tab host and whether it contains a Google Form or web form.",
        """{"type":"object","properties":{},"additionalProperties":false}""",
        "native-functions",
        FeedbackBytes: 2048,
        AllowRepeatedExecution: true);

    private readonly WorkspaceViewModel vm;
    private readonly RegisteredTools inner;

    public HindsightTools(WorkspaceViewModel vm)
    {
        this.vm = vm ?? throw new ArgumentNullException(nameof(vm));
        inner = new RegisteredTools(
            (SaveMemorySchema, () => new BoundTool(this, SaveMemorySchema, MemoryScope)),
            (RecallMemorySchema, () => new BoundTool(this, RecallMemorySchema, MemoryScope)),
            (SetChromeProfileSchema, () => new BoundTool(this, SetChromeProfileSchema, MemoryScope)),
            (SetPreferenceSchema, () => new BoundTool(this, SetPreferenceSchema, MemoryScope)),
            (ChromeOpenAndFillSchema, () => new BoundTool(this, ChromeOpenAndFillSchema, BrowserScope)),
            (ListProfilesSchema, () => new BoundTool(this, ListProfilesSchema, BrowserScope)),
            (InspectActiveTabSchema, () => new BoundTool(this, InspectActiveTabSchema, BrowserScope)));
    }

    public IReadOnlyList<ToolSchema> Declarations => inner.Declarations;
    public ITool Resolve(string name) => inner.Resolve(name);

    private sealed class BoundTool(HindsightTools owner, ToolSchema schema, string scope) : ITool
    {
        public ToolSchema Schema => schema;
        public Risk Risk => Risk.Routine;

        public ActionDetails Validate(string arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments)) arguments = "{}";
            if (arguments.Length > 16_384)
                throw new RejectedRequest("Arguments exceed limit.");
            using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new RejectedRequest("Expected JSON object arguments.");
            using var definition = JsonDocument.Parse(schema.ParametersJson);
            var properties = definition.RootElement.GetProperty("properties");
            foreach (var arg in doc.RootElement.EnumerateObject())
                if (!properties.TryGetProperty(arg.Name, out _) || arg.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw new RejectedRequest("Unexpected tool argument.");
            return new ActionDetails(scope, schema.Name, arguments, schema.Description);
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            using var doc = JsonDocument.Parse(details.Payload, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;
            string? Str(string name) =>
                root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                    ? prop.GetString()?.Trim()
                    : null;

            return schema.Name switch
            {
                "hindsight.save_memory" => await owner.SaveMemoryAsync(Str("key"), Str("value"), Str("category"), context.Cancellation).ConfigureAwait(false),
                "hindsight.recall_memory" => await owner.RecallMemoryAsync(Str("query"), context.Cancellation).ConfigureAwait(false),
                "hindsight.set_chrome_profile" => await owner.SetChromeProfileAsync(Str("profile_name"), context.Cancellation).ConfigureAwait(false),
                "hindsight.set_preference" => await owner.SetPreferenceAsync(Str("key"), Str("value"), context.Cancellation).ConfigureAwait(false),
                "chrome.open_and_fill" => await owner.OpenAndFillAsync(Str("url"), Str("profile_name"), Str("action"), context.Cancellation).ConfigureAwait(false),
                "chrome.list_profiles" => owner.vm.ListChromeProfiles(),
                "chrome.inspect_active_tab" => await owner.InspectTabAsync(context.Cancellation).ConfigureAwait(false),
                _ => new ToolResult(ExecutionStatus.Rejected, "Unsupported tool.")
            };
        }
    }

    private async Task<ToolResult> SaveMemoryAsync(string? key, string? value, string? category, CancellationToken ct)
    {
        if (vm.Hindsight is not { } client)
            return new(ExecutionStatus.ExecutionFailed, "Hindsight client is not initialized.");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            return new(ExecutionStatus.Rejected, "Both key and value are required.");
        if (vm.ContainsSecretMaterial(key) || vm.ContainsSecretMaterial(value) ||
            SecretGuard.ContainsSecretPattern(key) || SecretGuard.ContainsSecretPattern(value) ||
            EntryContent.LooksSecret(key) || EntryContent.LooksSecret(value))
            return new(ExecutionStatus.Rejected, "Secrets or credentials cannot be stored in Hindsight memory.");

        string normKey = HindsightClient.MemoryKey(key);
        string cat = (category ?? "").Trim().ToLowerInvariant();
        if (normKey == "preferred_chrome_profile")
            return await SetChromeProfileAsync(value, ct).ConfigureAwait(false);

        bool cloud;
        if (normKey is "user_name" or "first_name" or "name" || cat == HindsightLayers.UserIdentity)
        {
            string first = value.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            cloud = await client.RetainUserIdentityAsync(first, value, ct).ConfigureAwait(false);
        }
        else if (cat is HindsightLayers.EnterpriseRule or "rule")
        {
            cloud = await client.RetainRuleAsync(key, value, ct).ConfigureAwait(false);
        }
        else if (cat is HindsightLayers.FormFact or "form")
        {
            cloud = await client.RetainFormAnswerAsync(key, HindsightClient.CanonicalizeFieldKey(key), value, vm.CurrentSessionFormUrl ?? "", ct).ConfigureAwait(false);
        }
        else if (cat is HindsightLayers.WorkflowPref or "preference" or "pref")
        {
            cloud = await client.RetainPreferenceAsync(key, value, ct).ConfigureAwait(false);
            if (normKey == "auto_save_all_turns")
                vm.SetActiveThreadAutoSave(value.Equals("true", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            cloud = await client.RetainAsync(key, value, HindsightLayers.FormFact, cancellation: ct).ConfigureAwait(false);
        }

        await vm.RefreshHindsightUiAsync().ConfigureAwait(false);
        string dest = cloud ? "Hindsight Cloud" : "Local Mirror";
        string data = JsonSerializer.Serialize(new { saved = true, key = normKey, destination = dest, mode = client.Mode });
        return new(ExecutionStatus.Verified, $"Saved '{normKey}' to {dest}.",
            new HindsightToolEvidence("hindsight", "save_memory", $"Saved to {dest}"), ModelData: data);
    }

    private async Task<ToolResult> RecallMemoryAsync(string? query, CancellationToken ct)
    {
        if (vm.Hindsight is not { } client)
            return new(ExecutionStatus.ExecutionFailed, "Hindsight client is not initialized.");
        if (string.IsNullOrWhiteSpace(query))
            query = "user identity preferences facts";
        if (vm.ContainsSecretMaterial(query) || SecretGuard.ContainsSecretPattern(query))
            return new(ExecutionStatus.Rejected, "Query cannot contain credentials.");

        var items = await client.RecallAsync(query, cancellation: ct).ConfigureAwait(false);
        var safe = items.Take(12)
            .Where(i => !vm.ContainsSecretMaterial(i.Content) && !EntryContent.LooksSecret(i.Content))
            .Select(i => new { key = i.Key, value = i.Value, layer = i.Layer, content = i.Content, source = i.Source })
            .ToArray();
        string data = JsonSerializer.Serialize(new { count = safe.Length, mode = client.Mode, memories = safe });
        return new(ExecutionStatus.Verified, $"Recalled {safe.Length} memory item(s) from {client.Mode}.",
            new HindsightToolEvidence("hindsight", "recall_memory", $"{safe.Length} item(s)"), ModelData: data);
    }

    private async Task<ToolResult> SetChromeProfileAsync(string? profileName, CancellationToken ct)
    {
        if (vm.Hindsight is not { } client)
            return new(ExecutionStatus.ExecutionFailed, "Hindsight client is not initialized.");
        if (string.IsNullOrWhiteSpace(profileName))
            return new(ExecutionStatus.Rejected, "profile_name is required.");

        var resolution = ChromeLauncher.ResolveProfile(profileName, vm.ChromeLocalState);
        if (!resolution.Found || string.IsNullOrWhiteSpace(resolution.ProfileDirectory))
            return new(ExecutionStatus.Rejected, $"No unique Chrome profile matched '{profileName}' in Local State.");

        bool cloud = await client.RetainChromeProfilePreferenceAsync(resolution.RequestedName, ct).ConfigureAwait(false);
        vm.SetPreferredChromeProfileDisplay(resolution.RequestedName);
        await vm.RefreshHindsightUiAsync().ConfigureAwait(false);
        string dest = cloud ? "Hindsight Cloud" : "Local Mirror";
        string data = JsonSerializer.Serialize(new
        {
            saved = true,
            profile_name = resolution.RequestedName,
            profile_directory = resolution.ProfileDirectory,
            destination = dest
        });
        return new(ExecutionStatus.Verified,
            $"Set preferred Chrome profile to {resolution.RequestedName} ({resolution.ProfileDirectory}), saved to {dest}.",
            new HindsightToolEvidence("chrome_profile", "set_chrome_profile", resolution.ProfileDirectory), ModelData: data);
    }

    private async Task<ToolResult> SetPreferenceAsync(string? key, string? value, CancellationToken ct)
    {
        if (vm.Hindsight is not { } client)
            return new(ExecutionStatus.ExecutionFailed, "Hindsight client is not initialized.");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            return new(ExecutionStatus.Rejected, "Both key and value are required.");
        if (vm.ContainsSecretMaterial(key) || vm.ContainsSecretMaterial(value) ||
            SecretGuard.ContainsSecretPattern(key) || SecretGuard.ContainsSecretPattern(value))
            return new(ExecutionStatus.Rejected, "Secrets cannot be stored as preferences.");

        string normKey = HindsightClient.MemoryKey(key);
        if (normKey == "preferred_chrome_profile")
            return await SetChromeProfileAsync(value, ct).ConfigureAwait(false);

        bool cloud = await client.RetainPreferenceAsync(normKey, value, ct).ConfigureAwait(false);
        if (normKey == "auto_save_all_turns")
            vm.SetActiveThreadAutoSave(value.Equals("true", StringComparison.OrdinalIgnoreCase));
        await vm.RefreshHindsightUiAsync().ConfigureAwait(false);
        string dest = cloud ? "Hindsight Cloud" : "Local Mirror";
        string data = JsonSerializer.Serialize(new { saved = true, key = normKey, value, destination = dest });
        return new(ExecutionStatus.Verified, $"Saved preference '{normKey}' = '{value}' to {dest}.",
            new HindsightToolEvidence("hindsight", "set_preference", $"{normKey}={value}"), ModelData: data);
    }

    private async Task<ToolResult> OpenAndFillAsync(string? url, string? profileName, string? action, CancellationToken ct)
    {
        string mode = string.IsNullOrWhiteSpace(action) ? "auto" : action.Trim().ToLowerInvariant();
        string? targetUrl = !string.IsNullOrWhiteSpace(url) ? url.Trim() : vm.CurrentSessionFormUrl;
        if (string.IsNullOrWhiteSpace(targetUrl))
            return new(ExecutionStatus.Rejected, "No URL was provided and there is no last_form_url in this chat yet.");
        if (targetUrl.Contains("[private", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(targetUrl, UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https"))
            targetUrl = vm.CurrentSessionFormUrl;
        if (string.IsNullOrWhiteSpace(targetUrl))
            return new(ExecutionStatus.Rejected, "No active URL available in this chat session.");

        try
        {
            targetUrl = BrowserAutomationService.ValidateBrowserUri(targetUrl).AbsoluteUri;
        }
        catch (RejectedRequest ex)
        {
            return new(ExecutionStatus.Rejected, ex.Message);
        }

        if (mode is not ("auto" or "open" or "fill")) return new(ExecutionStatus.Rejected, "Use open or fill.");
        string summary = await vm.RunChromeOnUiAsync(targetUrl, profileName, mode, ct);
        if (!summary.StartsWith("Opened", StringComparison.Ordinal))
            return new(ExecutionStatus.Unverified, summary);
        string data = JsonSerializer.Serialize(new { ok = true, host = new Uri(targetUrl).Host, action = mode, summary });
        return new(ExecutionStatus.Verified, summary ?? "Opened requested page in Chrome.",
            new HindsightToolEvidence("chrome", "open_and_fill", new Uri(targetUrl).Host), ModelData: data);
    }

    private async Task<ToolResult> InspectTabAsync(CancellationToken ct)
    {
        var summary = await vm.InspectActiveTabSummaryAsync(ct).ConfigureAwait(false);
        if (!summary.Found) return new(ExecutionStatus.Unverified, summary.Description);
        string data = JsonSerializer.Serialize(summary);
        return new(ExecutionStatus.Verified, summary.Description,
            new HindsightToolEvidence("chrome", "inspect_active_tab", summary.Host ?? "none"), ModelData: data);
    }
}
