using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VendorSyncAI.Storage;

public static class HindsightLayers
{
    public const string UserIdentity = "user_identity";
    public const string WorkflowPref = "workflow_pref";
    public const string EnterpriseRule = "enterprise_rule";
    public const string DocumentKnowledge = "document";
    public const string FormFact = "form_fact";
}

public sealed record HindsightMemoryItem(
    string Id,
    string Content,
    string Layer,
    string Source,
    string? Key = null,
    string? Value = null,
    double? Score = null,
    string[]? Tags = null,
    DateTimeOffset? UpdatedAtUtc = null,
    string? DocumentId = null, string? ConversationId = null);

public sealed record HindsightEvent(
    string Id,
    DateTimeOffset TimestampUtc,
    string Operation,
    string Layer,
    string QueryOrContent,
    string ResultSummary,
    string Mode,
    string Source);

internal sealed record HindsightMirrorEntry(
    string Key,
    string Layer,
    string Value,
    string Content,
    string[] Tags,
    DateTimeOffset UpdatedAtUtc, string? DocumentId = null, string? ConversationId = null);

internal sealed class HindsightMirrorDocument
{
    public Dictionary<string, HindsightMirrorEntry> Facts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<HindsightMirrorEntry> Rules { get; set; } = [];
    public Dictionary<string, DateTimeOffset> DeletedDocuments { get; set; } = [];
    public DateTimeOffset? ClearedAt { get; set; }
    public HashSet<string> PendingDeletes { get; set; } = [];
    public List<HindsightMirrorEntry> Documents { get; set; } = [];
}

public sealed partial class HindsightClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object gate = new();
    private readonly SemaphoreSlim connectGate = new(1, 1);
    private readonly HttpClient http;
    private readonly bool ownsHttpClient;
    private readonly string mirrorPath;
    private readonly List<HindsightEvent> events = [];
    private HindsightMirrorDocument mirror = new();
    private DateTimeOffset retryAfterUtc = DateTimeOffset.MinValue;
    private bool cloudActive;
    private bool bankInitialized;
    private int cloudFactCount;

    public HindsightConfig Config { get; private set; }
    public string Mode => cloudActive ? "live_cloud" : "local_mirror";
    public bool IsCloudActive => cloudActive;
    public int CloudFactCount => cloudFactCount;
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    public HindsightClient(
        HindsightConfig config,
        string? mirrorRootDirectory = null,
        HttpClient? httpClient = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        string root = string.IsNullOrWhiteSpace(mirrorRootDirectory)
            ? Path.Combine(LocalStore.DefaultRoot, "hindsight")
            : Path.GetFullPath(mirrorRootDirectory);
        SecretGuard.EnsureSafeDirectory(root);
        mirrorPath = Path.Combine(root, "hindsight-mirror.json");
        LoadMirror();

        if (httpClient != null)
        {
            http = httpClient;
            ownsHttpClient = false;
        }
        else
        {
            http = new HttpClient(new HttpClientHandler
            {
                UseProxy = true,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            ownsHttpClient = true;
        }
    }

    public static HindsightClient CreateDefault(string? explicitRoot = null, string? mirrorRootDirectory = null)
        => new(DotEnvLoader.Load(explicitRoot), mirrorRootDirectory);

    public IReadOnlyList<HindsightEvent> GetEvents()
    {
        lock (gate) return events.OrderByDescending(e => e.TimestampUtc).ToArray();
    }

    public IReadOnlyList<HindsightMemoryItem> GetCachedItems()
    {
        lock (gate)
        {
            var list = new List<HindsightMemoryItem>();
            foreach (var entry in mirror.Facts.Values)
            {
                list.Add(new HindsightMemoryItem(
                    Id: "fact:" + entry.Key,
                    Content: entry.Content,
                    Layer: entry.Layer,
                    Source: "local_mirror",
                    Key: entry.Key,
                    Value: entry.Value,
                    Tags: entry.Tags,
                    UpdatedAtUtc: entry.UpdatedAtUtc, DocumentId: DocumentKey(entry), ConversationId: entry.ConversationId));
            }
            foreach (var rule in mirror.Rules)
            {
                list.Add(new HindsightMemoryItem(
                    Id: "rule:" + rule.Key,
                    Content: rule.Content,
                    Layer: rule.Layer,
                    Source: "local_mirror",
                    Key: rule.Key,
                    Value: rule.Value,
                    Tags: rule.Tags,
                    UpdatedAtUtc: rule.UpdatedAtUtc, DocumentId: DocumentKey(rule), ConversationId: rule.ConversationId));
            }
            foreach (var doc in mirror.Documents)
            {
                list.Add(new HindsightMemoryItem(
                    Id: "doc:" + doc.Key,
                    Content: doc.Content,
                    Layer: doc.Layer,
                    Source: "local_mirror",
                    Key: doc.Key,
                    Value: doc.Value,
                    Tags: doc.Tags,
                    UpdatedAtUtc: doc.UpdatedAtUtc, DocumentId: DocumentKey(doc), ConversationId: doc.ConversationId));
            }
            return list.OrderByDescending(i => i.UpdatedAtUtc ?? DateTimeOffset.MinValue).ToArray();
        }
    }

    public void UpdateConfig(HindsightConfig next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Config = next;
        bankInitialized = false;
        cloudActive = false;
        retryAfterUtc = DateTimeOffset.MinValue;
        LastError = null;
        StateChanged?.Invoke();
    }

    public async Task<bool> InitializeAsync(CancellationToken cancellation = default)
    {
        if (!Config.IsCloudConfigured)
        {
            cloudActive = false;
            bankInitialized = false;
            LastError = "HINDSIGHT_API_KEY is missing in .env or environment.";
            StateChanged?.Invoke();
            return false;
        }
        if (bankInitialized && cloudActive) return true;
        if (DateTimeOffset.UtcNow < retryAfterUtc) return false;

        await connectGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (bankInitialized && cloudActive) return true;
            var payload = new JsonObject
            {
                ["name"] = "VendorSync AI Organizational Memory",
                ["reflect_mission"] = "Remember user identity, Chrome profile preferences, uploaded documents, enterprise rules, and form answers across sessions."
            };
            using var response = await SendAsync(
                HttpMethod.Put,
                $"/v1/default/banks/{Uri.EscapeDataString(Config.BankId)}",
                payload,
                cancellation).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                MarkOffline($"Hindsight Cloud returned HTTP {(int)response.StatusCode}.");
                return false;
            }

            cloudActive = true;
            bankInitialized = true;
            LastError = null;
            RecordEvent("CONNECT", "system", Config.BankId, "Connected to Hindsight Cloud (live_cloud).", "hindsight_cloud");
            if (HasPendingDeletes) await FlushDeletesAsync(cancellation).ConfigureAwait(false);
            _ = RefreshBankStatsAsync(cancellation);
            StateChanged?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            MarkOffline("Could not reach Hindsight Cloud.");
            return false;
        }
        finally
        {
            connectGate.Release();
        }
    }

    private async Task RefreshBankStatsAsync(CancellationToken cancellation)
    {
        try
        {
            using var resp = await SendAsync(HttpMethod.Get, "/v1/default/banks", null, cancellation).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellation).ConfigureAwait(false);
            var banks = json?["banks"]?.AsArray();
            if (banks == null) return;
            foreach (var b in banks)
            {
                if (string.Equals(b?["bank_id"]?.ToString(), Config.BankId, StringComparison.OrdinalIgnoreCase) &&
                    b?["fact_count"]?.GetValue<int>() is int count)
                {
                    cloudFactCount = count;
                    StateChanged?.Invoke();
                    break;
                }
            }
        }
        catch { }
    }

    public async Task<bool> RetainAsync(
        string key,
        string value,
        string layer,
        string? content = null,
        string? documentId = null,
        string[]? tags = null,
        bool retainAsync = false,
        CancellationToken cancellation = default)
    {
        var owner = ConversationId?.Invoke();
        await mutation.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await RetainCoreAsync(key, value, layer, content, documentId, tags, retainAsync, cancellation, owner).ConfigureAwait(false);
        }
        finally { mutation.Release(); }
    }

    private async Task<bool> RetainCoreAsync(string key, string value, string layer, string? content,
        string? documentId, string[]? tags, bool retainAsync, CancellationToken cancellation, string? owner)
    {
        SecretGuard.EnsureNonSecret(key, nameof(key));
        SecretGuard.EnsureNonSecret(value, nameof(value));
        if (!string.IsNullOrWhiteSpace(content)) SecretGuard.EnsureNonSecret(content, nameof(content));

        string normalizedKey = NormalizeKey(key);
        string trimmedValue = value.Trim();
        string fullContent = string.IsNullOrWhiteSpace(content)
            ? $"{layer}: {key.Trim()} = {trimmedValue}"
            : content.Trim();
        string[] effectiveTags = (tags ?? [$"layer:{layer}", "agent:vendorsyncai"]).Distinct(StringComparer.Ordinal).ToArray();
        if (owner != null) effectiveTags = [.. effectiveTags, "conversation_id:" + owner];
        string docId = documentId ?? $"vendorsyncai-{layer}-{SafeDocSegment(normalizedKey)}";
        var now = DateTimeOffset.UtcNow;

        lock (gate)
        {
            var entry = new HindsightMirrorEntry(normalizedKey, layer, trimmedValue, fullContent, effectiveTags, now, docId, owner);
            if (Config.IsCloudConfigured)
            {
                var previous = layer switch
                {
                    HindsightLayers.EnterpriseRule => mirror.Rules.FirstOrDefault(i => i.Key == normalizedKey),
                    HindsightLayers.DocumentKnowledge => mirror.Documents.FirstOrDefault(i => i.Key == normalizedKey),
                    _ => mirror.Facts.GetValueOrDefault(normalizedKey)
                };
                if (previous?.DocumentId is { } old && old != docId)
                    mirror.PendingDeletes.Add("documents/" + Uri.EscapeDataString(old));
            }
            if (layer == HindsightLayers.EnterpriseRule)
            {
                mirror.Rules.RemoveAll(r => string.Equals(r.Key, normalizedKey, StringComparison.OrdinalIgnoreCase));
                mirror.Rules.Insert(0, entry);
            }
            else if (layer == HindsightLayers.DocumentKnowledge)
            {
                mirror.Documents.RemoveAll(d => string.Equals(d.Key, normalizedKey, StringComparison.OrdinalIgnoreCase));
                mirror.Documents.Insert(0, entry);
            }
            else
            {
                mirror.Facts[normalizedKey] = entry;
            }
            SaveMirrorLocked();
        }

        bool syncedCloud = false;
        await InitializeAsync(cancellation).ConfigureAwait(false);
        if (cloudActive && await FlushDeletesAsync(cancellation).ConfigureAwait(false))
        {
            try
            {
                var body = new JsonObject
                {
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["content"] = fullContent,
                            ["context"] = layer,
                            ["document_id"] = docId,
                            ["update_mode"] = "replace",
                            ["tags"] = new JsonArray(effectiveTags.Select(t => JsonValue.Create(t)).ToArray()),
                            ["metadata"] = new JsonObject
                            {
                                ["layer"] = layer,
                                ["document_id"] = docId,
                                ["conversation_id"] = owner ?? "",
                                ["key"] = normalizedKey,
                                ["updated_at_utc"] = now.ToString("O"),
                                ["value"] = trimmedValue
                            }
                        }
                    },
                    ["async"] = retainAsync
                };

                using var resp = await SendAsync(
                    HttpMethod.Post,
                    $"/v1/default/banks/{Uri.EscapeDataString(Config.BankId)}/memories",
                    body,
                    cancellation).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var result = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellation).ConfigureAwait(false);
                    syncedCloud = result?["success"]?.GetValue<bool>() == true;
                    if (syncedCloud) cloudFactCount++;
                    else MarkOffline("Hindsight Cloud did not acknowledge retention.");
                }
                else
                {
                    MarkOffline($"Retain failed with HTTP {(int)resp.StatusCode}.");
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                MarkOffline("Retain request to Hindsight Cloud failed.");
            }
        }

        RecordEvent("RETAIN", layer, $"{key.Trim()} = {(trimmedValue.Length > 80 ? trimmedValue[..80] + "…" : trimmedValue)}",
            syncedCloud ? "Retained to Hindsight Cloud" : "Saved to Local Mirror",
            syncedCloud ? "hindsight_cloud" : "local_mirror");
        StateChanged?.Invoke();
        return syncedCloud;
    }

    public async Task<IReadOnlyList<HindsightMemoryItem>> RecallAsync(
        string query,
        string? layerFilter = null,
        int maxTokens = 2048,
        string budget = "mid",
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        SecretGuard.EnsureNonSecret(query, nameof(query));

        var results = new List<HindsightMemoryItem>();
        bool fromCloud = false;
        await InitializeAsync(cancellation).ConfigureAwait(false);

        if (cloudActive)
        {
            try
            {
                var body = new JsonObject
                {
                    ["query"] = query.Trim(),
                    ["budget"] = budget,
                    ["max_tokens"] = Math.Clamp(maxTokens, 256, 4096),
                    // Read primary facts with document provenance, not a derived observation of deleted evidence.
                    ["types"] = new JsonArray("world", "experience")
                };
                if (!string.IsNullOrWhiteSpace(layerFilter))
                {
                    body["tags"] = new JsonArray($"layer:{layerFilter}");
                    body["tags_match"] = "any";
                }

                using var resp = await SendAsync(
                    HttpMethod.Post,
                    $"/v1/default/banks/{Uri.EscapeDataString(Config.BankId)}/memories/recall",
                    body,
                    cancellation).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode)
                {
                    fromCloud = true;
                    var json = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellation).ConfigureAwait(false);
                    if (json?["results"] is JsonArray arr)
                    {
                        foreach (var node in arr)
                        {
                            if (node is not JsonObject obj) continue;
                            string text = obj["text"]?.ToString() ?? "";
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            var meta = obj["metadata"] as JsonObject;
                            string itemLayer = meta?["layer"]?.ToString() ?? obj["context"]?.ToString() ?? layerFilter ?? "memory";
                            string? key = meta?["key"]?.ToString();
                            string? val = meta?["value"]?.ToString();
                            double? score = obj["scores"]?["final"]?.GetValue<double>();
                            string[] tags = obj["tags"] is JsonArray ta
                                ? ta.Select(t => t?.ToString() ?? "").Where(t => t.Length > 0).ToArray()
                                : [];
                            results.Add(new HindsightMemoryItem(
                                Id: obj["id"]?.ToString() ?? Guid.NewGuid().ToString("N"),
                                Content: text,
                                Layer: itemLayer,
                                Source: "hindsight_cloud",
                                Key: key,
                                Value: val,
                                Score: score,
                                Tags: tags,
                                UpdatedAtUtc: DateTimeOffset.TryParse(meta?["updated_at_utc"]?.ToString(),
                                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal,
                                    out var updated) ? updated : null,
                                DocumentId: obj["document_id"]?.ToString() ?? meta?["document_id"]?.ToString(),
                                ConversationId: meta?["conversation_id"]?.ToString()));
                        }
                    }
                }
                else
                {
                    MarkOffline($"Recall failed with HTTP {(int)resp.StatusCode}.");
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                MarkOffline("Recall request to Hindsight Cloud failed.");
            }
        }

        if (HasPendingDeletes) results.Clear();
        results.RemoveAll(IsSuppressed);
        // Merge with structured local cache so newly retained facts/rules are always immediately available.
        var localHits = RecallFromMirror(query, layerFilter);
        results.AddRange(localHits);
        // A relevance score or indexing order cannot supersede a newer explicit fact.
        var latest = results.Where(i => i.Key != null && i.Layer is
                HindsightLayers.WorkflowPref or HindsightLayers.FormFact or HindsightLayers.UserIdentity)
            .GroupBy(i => (i.Layer, Key: i.Key!.ToLowerInvariant()))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.UpdatedAtUtc).First());
        results.RemoveAll(i => i.Key != null && latest.TryGetValue((i.Layer, i.Key.ToLowerInvariant()), out var winner) &&
            !ReferenceEquals(i, winner));
        results = results.DistinctBy(i => i.Content, StringComparer.OrdinalIgnoreCase).ToList();
        int cloudHits = results.Count(i => i.Source == "hindsight_cloud");

        RecordEvent("RECALL", layerFilter ?? "all", query.Trim(),
            $"Hindsight Cloud {cloudHits} · Local Mirror {results.Count - cloudHits}",
            fromCloud && cloudHits > 0 ? "hindsight_cloud" : "local_mirror");
        StateChanged?.Invoke();
        return results;
    }

    public async Task<string> ReflectAsync(
        string query,
        string? context = null,
        string budget = "low",
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return "";
        SecretGuard.EnsureNonSecret(query, nameof(query));

        if (HasPendingDeletes) return BuildMirrorReflection(query);
        string summary = "";
        bool fromCloud = false;
        await InitializeAsync(cancellation).ConfigureAwait(false);

        if (cloudActive)
        {
            try
            {
                var body = new JsonObject
                {
                    ["query"] = query.Trim(),
                    ["budget"] = budget
                };
                if (!string.IsNullOrWhiteSpace(context))
                    body["context"] = context;

                using var resp = await SendAsync(
                    HttpMethod.Post,
                    $"/v1/default/banks/{Uri.EscapeDataString(Config.BankId)}/reflect",
                    body,
                    cancellation).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellation).ConfigureAwait(false);
                    summary = json?["text"]?.ToString()?.Trim() ?? "";
                    fromCloud = summary.Length > 0;
                }
                else
                {
                    MarkOffline($"Reflect failed with HTTP {(int)resp.StatusCode}.");
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                MarkOffline("Reflect request to Hindsight Cloud failed.");
            }
        }

        if (string.IsNullOrWhiteSpace(summary))
            summary = BuildMirrorReflection(query);

        RecordEvent("REFLECT", "synthesis", query.Trim(),
            "Reflection completed",
            fromCloud ? "hindsight_cloud" : "local_mirror");
        StateChanged?.Invoke();
        return summary;
    }

    public async Task<IReadOnlyList<HindsightMemoryItem>> ListCloudMemoriesAsync(int limit = 100, CancellationToken cancellation = default)
    {
        await InitializeAsync(cancellation).ConfigureAwait(false);
        if (!cloudActive) return GetCachedItems();

        try
        {
            using var resp = await SendAsync(
                HttpMethod.Get,
                $"/v1/default/banks/{Uri.EscapeDataString(Config.BankId)}/memories/list?limit={Math.Clamp(limit, 1, 200)}",
                null,
                cancellation).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return GetCachedItems();

            var json = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: cancellation).ConfigureAwait(false);
            var list = new List<HindsightMemoryItem>();
            if (json?["items"] is JsonArray arr)
            {
                foreach (var node in arr)
                {
                    if (node is not JsonObject obj) continue;
                    string text = obj["text"]?.ToString() ?? obj["content"]?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    var meta = obj["metadata"] as JsonObject;
                    string layer = meta?["layer"]?.ToString() ?? obj["context"]?.ToString() ?? "cloud";
                    string? key = meta?["key"]?.ToString() ?? obj["document_id"]?.ToString();
                    string? val = meta?["value"]?.ToString();
                    list.Add(new HindsightMemoryItem(
                        Id: obj["id"]?.ToString() ?? Guid.NewGuid().ToString("N"),
                        Content: text,
                        Layer: layer,
                        Source: "hindsight_cloud",
                        Key: key,
                        Value: val,
                        UpdatedAtUtc: DateTimeOffset.TryParse(meta?["updated_at_utc"]?.ToString() ?? obj["updated_at"]?.ToString(),
                            out var updated) ? updated : null,
                        DocumentId: obj["document_id"]?.ToString() ?? meta?["document_id"]?.ToString(),
                        ConversationId: meta?["conversation_id"]?.ToString()));
                }
            }
            cloudFactCount = json?["total"]?.GetValue<int>() ?? list.Count;
            if (HasPendingDeletes) return GetCachedItems();
            var cached = GetCachedItems();
            list.RemoveAll(i => IsSuppressed(i) || cached.Any(c => c.DocumentId == i.DocumentId));
            return cached.Concat(list).ToArray();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch { }
        return GetCachedItems();
    }

    public Task<bool> RetainUserIdentityAsync(string firstName, string? fullName = null, CancellationToken cancellation = default)
    {
        string cleanFirst = firstName.Trim();
        string cleanFull = string.IsNullOrWhiteSpace(fullName) ? cleanFirst : fullName.Trim();
        string prose = cleanFirst.Equals(cleanFull, StringComparison.OrdinalIgnoreCase)
            ? $"User identity: The user's name is {cleanFirst}."
            : $"User identity: The user's first name is {cleanFirst} (full name: {cleanFull}).";
        return RetainAsync(
            key: "user_name",
            value: cleanFirst,
            layer: HindsightLayers.UserIdentity,
            content: prose,
            documentId: "vendorsyncai-user-identity",
            tags: [$"layer:{HindsightLayers.UserIdentity}", "user:active"],
            cancellation: cancellation);
    }

    public async Task<string?> RecallUserFirstNameAsync(CancellationToken cancellation = default)
    {
        lock (gate)
            if (mirror.Facts.TryGetValue("user_name", out var saved) && saved.Layer == HindsightLayers.UserIdentity)
                return FirstToken(saved.Value);
        var recalled = await RecallAsync("What is the user's name or identity?", HindsightLayers.UserIdentity, 1024, "low", cancellation)
            .ConfigureAwait(false);
        foreach (var item in recalled.OrderByDescending(i => i.UpdatedAtUtc))
        {
            if (string.Equals(item.Key, "user_name", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Value))
                return FirstToken(item.Value);
            if (TryExtractNameFromText(item.Content, out var extracted))
                return extracted;
        }

        return null;
    }

    public Task<bool> RetainChromeProfilePreferenceAsync(string profileName, CancellationToken cancellation = default)
    {
        string clean = profileName.Trim();
        return RetainAsync(
            key: "preferred_chrome_profile",
            value: clean,
            layer: HindsightLayers.WorkflowPref,
            content: $"Workflow preference: Always use the '{clean}' Chrome account/profile when opening Chrome.",
            documentId: "vendorsyncai-pref-chrome-profile",
            tags: [$"layer:{HindsightLayers.WorkflowPref}", "chrome:profile"],
            cancellation: cancellation);
    }

    public async Task<string?> RecallPreferredChromeProfileAsync(CancellationToken cancellation = default)
    {
        var recalled = await RecallAsync("preferred Chrome profile or account when opening Chrome", HindsightLayers.WorkflowPref, 1024, "low", cancellation)
            .ConfigureAwait(false);
        const string key = "preferred_chrome_profile";
        var newest = recalled.Where(i => string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(i.Value))
            .OrderByDescending(i => i.UpdatedAtUtc).FirstOrDefault();
        lock (gate)
        {
            // Compare again under the lock. A new preference may have arrived while awaiting recall.
            if (mirror.Facts.TryGetValue(key, out var local) &&
                (newest?.UpdatedAtUtc == null || local.UpdatedAtUtc >= newest.UpdatedAtUtc))
                return local.Value;
            if (newest?.UpdatedAtUtc is { } timestamp)
            {
                mirror.Facts[key] = new(key, HindsightLayers.WorkflowPref, newest.Value!.Trim(),
                    newest.Content, newest.Tags ?? [], timestamp, newest.DocumentId, newest.ConversationId);
                SaveMirrorLocked();
            }
        }
        return newest?.Value?.Trim();
    }

    public Task<bool> RetainPreferenceAsync(string key, string value, CancellationToken cancellation = default)
    {
        string cleanKey = NormalizeKey(key);
        if (cleanKey == "preferred_chrome_profile")
            return RetainChromeProfilePreferenceAsync(value, cancellation);
        string cleanVal = value.Trim();
        return RetainAsync(
            key: cleanKey,
            value: cleanVal,
            layer: HindsightLayers.WorkflowPref,
            content: $"Workflow preference: {cleanKey} = {cleanVal}.",
            documentId: $"vendorsyncai-pref-{SafeDocSegment(cleanKey)}",
            tags: [$"layer:{HindsightLayers.WorkflowPref}", $"pref:{SafeDocSegment(cleanKey)}"],
            cancellation: cancellation);
    }

    public async Task<string?> RecallPreferenceAsync(string key, CancellationToken cancellation = default)
    {
        string cleanKey = NormalizeKey(key);
        if (cleanKey == "preferred_chrome_profile")
            return await RecallPreferredChromeProfileAsync(cancellation).ConfigureAwait(false);
        var recalled = await RecallAsync($"workflow preference {cleanKey.Replace('_', ' ')}", HindsightLayers.WorkflowPref, 512, "low", cancellation)
            .ConfigureAwait(false);
        var newest = recalled
            .Where(i => string.Equals(i.Key, cleanKey, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(i.Value))
            .OrderByDescending(i => i.UpdatedAtUtc)
            .FirstOrDefault();
        lock (gate)
        {
            if (mirror.Facts.TryGetValue(cleanKey, out var local) &&
                (newest?.UpdatedAtUtc == null || local.UpdatedAtUtc >= newest.UpdatedAtUtc))
                return local.Value;
        }
        return newest?.Value?.Trim();
    }

    public Task<bool> RetainRuleAsync(string title, string ruleContent, CancellationToken cancellation = default)
    {
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? $"rule-{Guid.NewGuid():N}"[..12] : title.Trim();
        return RetainAsync(
            key: cleanTitle,
            value: ruleContent.Trim(),
            layer: HindsightLayers.EnterpriseRule,
            content: $"Enterprise rule ({cleanTitle}): {ruleContent.Trim()}",
            documentId: $"vendorsyncai-rule-{SafeDocSegment(cleanTitle)}",
            tags: [$"layer:{HindsightLayers.EnterpriseRule}", "rule:active"],
            cancellation: cancellation);
    }

    public async Task<bool> RetainDocumentAsync(string filename, string content, CancellationToken cancellation = default)
    {
        SecretGuard.EnsureNonSecret(filename, nameof(filename));
        SecretGuard.EnsureNonSecret(content, nameof(content));
        string cleanName = Path.GetFileName(filename.Trim());
        string bounded = content.Length > 12_000 ? content[..12_000] : content;
        string docHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cleanName + "\n" + bounded)))[..16].ToLowerInvariant();
        return await RetainAsync(
            key: cleanName,
            value: bounded.Length > 400 ? bounded[..400] + "…" : bounded,
            layer: HindsightLayers.DocumentKnowledge,
            content: $"Uploaded document '{cleanName}':\n{bounded}",
            documentId: $"vendorsyncai-doc-{docHash}",
            tags: [$"layer:{HindsightLayers.DocumentKnowledge}", "document:uploaded"],
            cancellation: cancellation).ConfigureAwait(false);
    }

    public Task<bool> RetainFormAnswerAsync(string fieldLabel, string canonicalKey, string value, string sourceUrl, CancellationToken cancellation = default)
    {
        string cleanLabel = fieldLabel.Trim();
        string cleanCanonical = NormalizeKey(string.IsNullOrWhiteSpace(canonicalKey) ? cleanLabel : canonicalKey);
        string cleanVal = value.Trim();
        string prose = $"Form answer: Field '{cleanLabel}' (canonical key '{cleanCanonical}') = {cleanVal}.";
        return RetainAsync(
            key: cleanCanonical,
            value: cleanVal,
            layer: HindsightLayers.FormFact,
            content: prose,
            documentId: $"vendorsyncai-form-{SafeDocSegment(cleanCanonical)}",
            tags: [$"layer:{HindsightLayers.FormFact}", "form:learned"],
            cancellation: cancellation);
    }

    public async Task<Dictionary<string, HindsightMemoryItem>> LookupFormFactsAsync(IEnumerable<string> fieldLabels, CancellationToken cancellation = default)
    {
        string joined = string.Join(", ", fieldLabels.Where(l => !string.IsNullOrWhiteSpace(l)).Take(25));
        var recalled = await RecallAsync(
            string.IsNullOrWhiteSpace(joined) ? "user and form field answers" : $"form field answers for: {joined}",
            null,
            maxTokens: 3072,
            budget: "mid",
            cancellation: cancellation).ConfigureAwait(false);

        var candidates = recalled.Where(i => i.Layer is not (HindsightLayers.WorkflowPref or HindsightLayers.EnterpriseRule))
            .OrderByDescending(i => i.UpdatedAtUtc).ToList();
        lock (gate)
        {
            foreach (var f in mirror.Facts.Values)
            {
                if (f.Layer == HindsightLayers.WorkflowPref) continue;
                if (!candidates.Any(c => c.UpdatedAtUtc >= f.UpdatedAtUtc && string.Equals(c.Key, f.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add(new HindsightMemoryItem(
                        Id: "mirror:" + f.Key,
                        Content: f.Content,
                        Layer: f.Layer,
                        Source: "local_mirror",
                        Key: f.Key,
                        Value: f.Value,
                        Tags: f.Tags,
                        UpdatedAtUtc: f.UpdatedAtUtc));
                }
            }
        }

        candidates = candidates.OrderByDescending(i => i.UpdatedAtUtc).ToList();
        var map = new Dictionary<string, HindsightMemoryItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLabel in fieldLabels)
        {
            if (string.IsNullOrWhiteSpace(rawLabel) || map.ContainsKey(rawLabel)) continue;
            var match = FindBestFactMatch(rawLabel, candidates);
            if (match != null)
                map[rawLabel] = match;
        }
        return map;
    }

    public void ClearLocalMirror()
    {
        lock (gate)
        {
            mirror = new HindsightMirrorDocument();
            events.Clear();
            SaveMirrorLocked();
        }
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        connectGate.Dispose();
        if (ownsHttpClient) http.Dispose();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, JsonObject? body, CancellationToken cancellation)
    {
        var uri = new Uri(Config.ApiUrl.TrimEnd('/') + relativePath, UriKind.Absolute);
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.ApiKey);
        req.Headers.UserAgent.ParseAdd("vendorsyncai-desktop/1.0");
        if (body != null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await http.SendAsync(req, cancellation).ConfigureAwait(false);
    }

    private void MarkOffline(string error)
    {
        cloudActive = false;
        bankInitialized = false;
        LastError = error;
        retryAfterUtc = DateTimeOffset.UtcNow.AddSeconds(15);
        StateChanged?.Invoke();
    }

    private void RecordEvent(string operation, string layer, string queryOrContent, string resultSummary, string source)
    {
        lock (gate)
        {
            events.Add(new HindsightEvent(
                Id: "hs-" + Guid.NewGuid().ToString("N")[..8],
                TimestampUtc: DateTimeOffset.UtcNow,
                Operation: operation,
                Layer: layer,
                QueryOrContent: "[private]",
                ResultSummary: resultSummary,
                Mode: source == "hindsight_cloud" ? "live_cloud" : "local_mirror",
                Source: source));
            if (events.Count > 200)
                events.RemoveRange(0, events.Count - 200);
        }
    }

    private IReadOnlyList<HindsightMemoryItem> RecallFromMirror(string query, string? layerFilter)
    {
        var qTokens = Tokenize(query);
        lock (gate)
        {
            var pool = new List<HindsightMirrorEntry>();
            pool.AddRange(mirror.Facts.Values);
            pool.AddRange(mirror.Rules);
            pool.AddRange(mirror.Documents);

            return pool
                .Where(e => string.IsNullOrWhiteSpace(layerFilter) || string.Equals(e.Layer, layerFilter, StringComparison.OrdinalIgnoreCase))
                .Select(e =>
                {
                    var textTokens = Tokenize(e.Key + " " + e.Value + " " + e.Content);
                    int overlap = qTokens.Count(t => textTokens.Contains(t));
                    double score = qTokens.Count == 0 ? 0.5 : 0.4 + 0.6 * ((double)overlap / qTokens.Count);
                    return new HindsightMemoryItem(
                        Id: "mirror:" + e.Key,
                        Content: e.Content,
                        Layer: e.Layer,
                        Source: "local_mirror",
                        Key: e.Key,
                        Value: e.Value,
                        Score: score,
                        Tags: e.Tags,
                        UpdatedAtUtc: e.UpdatedAtUtc, DocumentId: DocumentKey(e), ConversationId: e.ConversationId);
                })
                .OrderByDescending(i => i.Score ?? 0)
                .Take(25)
                .ToArray();
        }
    }

    private string BuildMirrorReflection(string query)
    {
        var matches = RecallFromMirror(query, null).Take(6).ToArray();
        if (matches.Length == 0) return "No relevant memories are stored yet.";
        return string.Join("\n", matches.Select(m => $"- [{m.Layer}] {m.Content}"));
    }

    private void LoadMirror()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(mirrorPath)) return;
                SecretGuard.EnsureNotReparseFile(mirrorPath);
                string json = File.ReadAllText(mirrorPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<HindsightMirrorDocument>(json, JsonOptions);
                if (loaded != null)
                {
                    mirror = new HindsightMirrorDocument
                    {
                        Facts = new Dictionary<string, HindsightMirrorEntry>(loaded.Facts, StringComparer.OrdinalIgnoreCase),
                        Rules = loaded.Rules ?? [],
                        Documents = loaded.Documents ?? [],
                        PendingDeletes = loaded.PendingDeletes ?? [],
                        DeletedDocuments = loaded.DeletedDocuments ?? [],
                        ClearedAt = loaded.ClearedAt
                    };
                }
            }
            catch { mirror = new HindsightMirrorDocument(); }
        }
    }

    private void SaveMirrorLocked()
    {
        string tmp = mirrorPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(mirror, JsonOptions), Encoding.UTF8);
        File.Move(tmp, mirrorPath, overwrite: true);
    }

    public static string CanonicalizeFieldKey(string rawLabel)
    {
        string norm = NormalizeKey(rawLabel);
        string? explicitKey = norm switch
        {
            "describe_a_project_you_are_currently_working_on" or "name_and_describe_the_project_you_are_working_on" or "project_description" or "project_details"
                => "project_description",
            "name" or "your_name" or "full_name" or "applicant_name" or "contact_name" or "primary_contact" or "primary_contact_name" or "authorized_signatory_name" or "signatory_name"
                => "full_name",
            "first_name" => "first_name",
            "email" or "email_address" or "your_email" or "business_email" or "corporate_email" or "work_email" or "official_email_address" or "official_email" or "contact_email"
                => "email",
            "phone" or "phone_number" or "mobile" or "mobile_number" or "contact_phone" or "contact_number" or "telephone"
                => "phone",
            "company" or "company_name" or "organization" or "organization_name" or "legal_name" or "company_legal_name" or "registered_business_name" or "registered_company_name" or "business_name" or "vendor_name" or "supplier_name"
                => "company_legal_name",
            "address" or "registered_address" or "street_address" or "office_address" or "company_address" or "location"
                => "registered_address",
            "city" or "registered_city" => "city",
            "state" or "primary_warehouse_state" or "warehouse_state" => "state",
            "pin" or "pin_code" or "postal_code" or "zip" or "zip_code" => "pin_code",
            "gst" or "gstin" or "gst_number" or "gstin_tax_id" or "tax_id" => "gstin",
            "pan" or "pan_number" or "pan_ein" or "ein" => "pan",
            "bank_account" or "bank_account_number" or "account_number" => "bank_account_number",
            "ifsc" or "ifsc_code" or "bank_ifsc" or "bank_ifsc_code" => "ifsc_code",
            "bank_name" => "bank_name",
            "po_number" or "purchase_order" or "purchase_order_number" => "po_number",
            "payment_terms" or "payment_terms_preference" => "payment_terms",
            "role" or "designation" or "job_title" or "title" => "designation",
            "website" or "company_website" or "url" => "website",
            "college" or "university" or "college_name" or "university_name" or "institution" or "educational_institution"
                or "what_is_the_name_of_educational_institution" or "which_college_or_university_do_you_study_at"
                => "institution",
            "degree" or "degree_and_specialization" or "degree_and_department" or "specify_current_degree_and_specialization" or "what_is_degree_and_department"
                => "degree_specialization",
            "academic_year" or "year_of_study" or "which_academic_year_are_you_pursuing" or "which_year_of_study_are_you_currently_in"
                => "academic_year",
            "reg_no" or "registration_no" or "registration_number" or "registration_numer" or "reg_number" or "roll_number"
                => "registration_number",
            "date_of_birth" or "dob" or "birth_date"
                => "date_of_birth",
            _ => null
        };
        if (explicitKey != null) return explicitKey;

        if (norm.Contains("project", StringComparison.Ordinal) && !norm.EndsWith("_code", StringComparison.Ordinal)) return "project_description";
        if (norm.Contains("registration_num", StringComparison.Ordinal)) return "registration_number";
        if (norm.Contains("date_of_birth", StringComparison.Ordinal)) return "date_of_birth";
        if (norm.Contains("institution", StringComparison.Ordinal) || norm.Contains("college", StringComparison.Ordinal) || norm.Contains("university", StringComparison.Ordinal))
            return "institution";
        if (norm.Contains("degree", StringComparison.Ordinal) && (norm.Contains("specialization", StringComparison.Ordinal) || norm.Contains("department", StringComparison.Ordinal)))
            return "degree_specialization";
        if (norm.Contains("academic_year", StringComparison.Ordinal) || norm.Contains("year_of_study", StringComparison.Ordinal))
            return "academic_year";
        return norm;
    }

    private static HindsightMemoryItem? FindBestFactMatch(string rawLabel, IReadOnlyList<HindsightMemoryItem> candidates)
    {
        string targetCanonical = CanonicalizeFieldKey(rawLabel);
        string targetNorm = NormalizeKey(rawLabel);
        var targetTokens = Tokenize(rawLabel);

        // 1. Exact key or canonical key match
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c.Key) || string.IsNullOrWhiteSpace(c.Value)) continue;
            string candNorm = NormalizeKey(c.Key);
            string candCanonical = CanonicalizeFieldKey(c.Key);
            if (candNorm.Equals(targetNorm, StringComparison.OrdinalIgnoreCase) ||
                candCanonical.Equals(targetCanonical, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }

        // 2. Semantic/value extraction from cloud prose (e.g., "Field 'Business Email' (canonical key 'email') = anish@example.com")
        foreach (var c in candidates)
        {
            if (TryExtractFieldAssignment(c.Content, out var extractedKey, out var extractedVal))
            {
                string exCanon = CanonicalizeFieldKey(extractedKey);
                if (exCanon.Equals(targetCanonical, StringComparison.OrdinalIgnoreCase) ||
                    NormalizeKey(extractedKey).Equals(targetNorm, StringComparison.OrdinalIgnoreCase))
                {
                    return c with { Key = extractedKey, Value = extractedVal };
                }
            }
        }

        // 3. Token overlap on explicit key-value facts (exclude long uploaded docs from false-positive direct matches)
        HindsightMemoryItem? best = null;
        double bestScore = 0;
        foreach (var c in candidates)
        {
            if (c.Layer == HindsightLayers.DocumentKnowledge || string.IsNullOrWhiteSpace(c.Key) || string.IsNullOrWhiteSpace(c.Value))
                continue;
            var keyTokens = Tokenize(c.Key);
            if (keyTokens.Count == 0 || targetTokens.Count == 0) continue;
            int shared = targetTokens.Count(t => keyTokens.Contains(t));
            if (shared == 0) continue;
            double jaccard = (double)shared / Math.Max(targetTokens.Count, keyTokens.Count);
            if (jaccard >= 0.6 && jaccard > bestScore)
            {
                bestScore = jaccard;
                best = c;
            }
        }
        return best;
    }

    private static bool TryExtractNameFromText(string text, out string firstName)
    {
        firstName = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = NameExtractionRegex().Match(text);
        if (m.Success)
        {
            firstName = FirstToken(m.Groups["name"].Value);
            return firstName.Length > 0;
        }
        // Handle bare single/two-word reflection reply like "Anish" or "**Anish**"
        string stripped = Regex.Replace(text.Trim(), @"[\*`""'\.\!\?]", "").Trim();
        if (stripped.Length is >= 2 and <= 32 && !stripped.Contains(' ') &&
            !stripped.Equals("unknown", StringComparison.OrdinalIgnoreCase) &&
            !stripped.Equals("none", StringComparison.OrdinalIgnoreCase) &&
            stripped.All(char.IsLetter))
        {
            firstName = stripped;
            return true;
        }
        return false;
    }

    private static bool TryExtractFieldAssignment(string content, out string key, out string value)
    {
        key = "";
        value = "";
        var m = FieldAssignmentRegex().Match(content);
        if (!m.Success) return false;
        key = m.Groups["key"].Value.Trim();
        value = m.Groups["val"].Value.Trim().Trim('"', '\'', '.');
        return key.Length > 0 && value.Length > 0;
    }

    private static string FirstToken(string value)
    {
        var clean = value.Trim().Trim('"', '\'', '.', '!', '?');
        int space = clean.IndexOf(' ');
        return space > 0 ? clean[..space] : clean;
    }

    public static string MemoryKey(string raw) => NormalizeKey(raw);

    private static string NormalizeKey(string raw)
    {
        string lower = Regex.Replace(raw.ToLowerInvariant(), @"\b(required|optional|please enter|enter your|your)\b", " ");
        lower = Regex.Replace(lower, @"[^a-z0-9]+", "_").Trim('_');
        return lower.Length == 0 ? "field" : lower.Length <= 80 ? lower : lower[..80];
    }

    private static string SafeDocSegment(string key) =>
        Regex.Replace(key.ToLowerInvariant(), @"[^a-z0-9\-_]+", "-").Trim('-');

    private static HashSet<string> Tokenize(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value)
            .Where(t => t.Length > 1 && t is not ("the" or "and" or "for" or "with" or "your" or "enter" or "please" or "what" or "is"))
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"(?i)(?:user['’]?s\s+(?:first\s+)?name\s+is|primary\s+user['’]?s\s+name\s+is|my\s+name\s+is|call\s+me)\s+\*{0,2}(?<name>[A-Za-z][A-Za-z\-]{1,30})\*{0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex NameExtractionRegex();

    [GeneratedRegex(@"(?i)(?:canonical key\s+['""](?<key>[^'""]+)['""]\s*\)|Field\s+['""](?<key>[^'""]+)['""])\s*=\s*(?<val>[^\r\n]+?)(?:\.\s*Question|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FieldAssignmentRegex();
}
