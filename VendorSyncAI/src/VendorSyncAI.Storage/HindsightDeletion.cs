using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace VendorSyncAI.Storage;

public sealed partial class HindsightClient
{
    private readonly SemaphoreSlim mutation = new(1, 1);
    public Func<string?>? ConversationId { get; set; }
    public bool HasPendingDeletes { get { lock (gate) return mirror.PendingDeletes.Count > 0; } }

    private static string DocumentKey(HindsightMirrorEntry e) => e.DocumentId ?? (e.Key, e.Layer) switch
    {
        ("user_name", _) => "vendorsyncai-user-identity",
        ("preferred_chrome_profile", _) => "vendorsyncai-pref-chrome-profile",
        (_, HindsightLayers.FormFact) => "vendorsyncai-form-" + SafeDocSegment(e.Key),
        (_, HindsightLayers.EnterpriseRule) => "vendorsyncai-rule-" + SafeDocSegment(e.Key),
        _ => $"vendorsyncai-{e.Layer}-{SafeDocSegment(e.Key)}"
    };

    // A successful DELETE and the recall index can briefly disagree. Keep only the
    // document fingerprint and cutoff, so later explicit writes to the same key still win.
    private static string DocumentFingerprint(string id) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));

    private bool IsSuppressed(HindsightMemoryItem item)
    {
        if (IsLegacyFixture(item)) return true;
        lock (gate)
        {
            if (mirror.ClearedAt is { } cleared && item.UpdatedAtUtc is { } stamp && stamp <= cleared) return true;
            string? document = item.DocumentId ?? (item.Key == "user_name" ? "vendorsyncai-user-identity" : null);
            return !string.IsNullOrEmpty(document) && mirror.DeletedDocuments.TryGetValue(DocumentFingerprint(document), out var cutoff)
                && (item.UpdatedAtUtc == null || item.UpdatedAtUtc <= cutoff);
        }
    }

    // Earlier demonstration records lack ownership. Never reject a newly taught value.
    private static bool IsLegacyFixture(HindsightMemoryItem item)
    {
        if (!string.IsNullOrEmpty(item.ConversationId)) return false;
        return item.DocumentId?.StartsWith("vendorsync-demo-", StringComparison.Ordinal) == true ||
            item.Content.Contains("VayuCloud", StringComparison.OrdinalIgnoreCase) ||
            item.Content.Contains("Example College", StringComparison.OrdinalIgnoreCase) ||
            item.Value is "123456" or "2000-01-02" or "50200048192734" or "ABCD";
    }

    public Task<bool> DeleteConversationAsync(string id) =>
        DeleteAsync(item => item.ConversationId == id, null, false);

    public Task<bool> DeleteItemAsync(HindsightMemoryItem item) =>
        DeleteAsync(i => i.Id == item.Id || item.DocumentId != null && i.DocumentId == item.DocumentId, item, false);

    public Task<bool> ClearMemoryAsync() => DeleteAsync(_ => true, null, true);

    private async Task<bool> DeleteAsync(Func<HindsightMemoryItem, bool> matches, HindsightMemoryItem? selected, bool all)
    {
        await mutation.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                var remove = GetCachedItems().Where(matches).ToList();
                if (selected != null && selected.Source == "hindsight_cloud")
                {
                    if (string.IsNullOrWhiteSpace(selected.DocumentId)) return false;
                    remove.Add(selected);
                }
                foreach (var item in remove)
                {
                    if (item.Id.StartsWith("fact:", StringComparison.Ordinal) && item.Key != null)
                        mirror.Facts.Remove(item.Key);
                    if (item.DocumentId != null)
                    {
                        foreach (var factKey in mirror.Facts
                                     .Where(kv => DocumentKey(kv.Value) == item.DocumentId)
                                     .Select(kv => kv.Key)
                                     .ToArray())
                            mirror.Facts.Remove(factKey);
                    }
                    mirror.Rules.RemoveAll(e => DocumentKey(e) == item.DocumentId || (item.Id.StartsWith("rule:", StringComparison.Ordinal) && e.Key == item.Key));
                    mirror.Documents.RemoveAll(e => DocumentKey(e) == item.DocumentId || (item.Id.StartsWith("doc:", StringComparison.Ordinal) && e.Key == item.Key));
                    if (item.DocumentId != null)
                        mirror.DeletedDocuments[DocumentFingerprint(item.DocumentId)] = DateTimeOffset.UtcNow;
                    if (Config.IsCloudConfigured && !all && item.DocumentId != null)
                        mirror.PendingDeletes.Add("documents/" + Uri.EscapeDataString(item.DocumentId));
                }
                if (all)
                {
                    mirror.ClearedAt = DateTimeOffset.UtcNow;
                    mirror.PendingDeletes.Clear();
                    if (Config.IsCloudConfigured) mirror.PendingDeletes.Add("memories");
                    cloudFactCount = 0;
                }
                events.Clear();
                SaveMirrorLocked();
            }
            StateChanged?.Invoke();
            if (!HasPendingDeletes) return true;
            await InitializeAsync().ConfigureAwait(false);
            return !HasPendingDeletes || cloudActive && await FlushDeletesAsync(default).ConfigureAwait(false);
        }
        finally { mutation.Release(); }
    }

    private async Task<bool> FlushDeletesAsync(CancellationToken token)
    {
        string[] pending;
        lock (gate) pending = mirror.PendingDeletes.ToArray();
        foreach (var path in pending)
        {
            if (path != "memories" && (!path.StartsWith("documents/", StringComparison.Ordinal) ||
                path[10..].IndexOfAny(['/', '\\', '?', '#']) >= 0 || path[10..] is "." or ".." or "")) return false;
            try
            {
                using var response = await SendAsync(HttpMethod.Delete,
                    $"/v1/default/banks/{Uri.EscapeDataString(Config.BankId)}/{path}", null, token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.NotFound || path == "memories")
                {
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != HttpStatusCode.NoContent &&
                        (await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: token).ConfigureAwait(false))?["success"]?.GetValue<bool>() != true)
                        return false;
                }
                lock (gate) { mirror.PendingDeletes.Remove(path); SaveMirrorLocked(); }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException
                or System.Text.Json.JsonException or InvalidOperationException)
            {
                MarkOffline("Cloud deletion pending. Reconnect to retry.");
                return false;
            }
        }
        return true;
    }
}
