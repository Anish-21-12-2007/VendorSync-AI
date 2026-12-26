using System.Text.Json;
using System.Text.RegularExpressions;

namespace VendorSyncAI.Storage;

public sealed record VendorEntityProfile(
    string EntityId,
    string FullName = "",
    string CompanyLegalName = "",
    string City = "",
    string Email = "",
    string Phone = "",
    string Gstin = "",
    string Pan = "",
    string Address = "",
    string BankAccountNumber = "",
    string IfscCode = "",
    IReadOnlyList<string>? PdfPaths = null,
    string Source = "local_mirror",
    DateTimeOffset? UpdatedAtUtc = null,
    string? DocumentId = null)
{
    public string DisplayName => !string.IsNullOrWhiteSpace(FullName)
        ? FullName
        : !string.IsNullOrWhiteSpace(CompanyLegalName)
            ? CompanyLegalName
            : EntityId;

    public string ShortDescriptor
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(CompanyLegalName) && !string.Equals(CompanyLegalName, DisplayName, StringComparison.OrdinalIgnoreCase))
                parts.Add(CompanyLegalName);
            if (!string.IsNullOrWhiteSpace(City)) parts.Add(City);
            if (!string.IsNullOrWhiteSpace(Email)) parts.Add(Email);
            if (!string.IsNullOrWhiteSpace(Phone) && Phone.Length >= 4)
                parts.Add($"••{Phone[^4..]}");
            return parts.Count > 0 ? string.Join(", ", parts) : EntityId;
        }
    }

    public Dictionary<string, string> ToFieldDictionary()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Put(string key, string val) { if (!string.IsNullOrWhiteSpace(val)) dict[key] = val.Trim(); }
        Put("full_name", FullName);
        Put("company_legal_name", CompanyLegalName);
        Put("city", City);
        Put("email", Email);
        Put("phone", Phone);
        Put("gstin", Gstin);
        Put("pan", Pan);
        Put("registered_address", Address);
        Put("address", Address);
        Put("bank_account_number", BankAccountNumber);
        Put("ifsc_code", IfscCode);
        return dict;
    }

    public static VendorEntityProfile FromDictionary(
        IReadOnlyDictionary<string, string> fields,
        string? explicitId = null,
        IReadOnlyList<string>? pdfPaths = null)
    {
        string Get(params string[] keys)
        {
            foreach (var k in keys)
                if (fields.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v))
                    return v.Trim();
            return "";
        }

        string name = Get("full_name", "name", "contact_name", "primary_contact");
        string company = Get("company_legal_name", "legal_name", "company", "vendor_name");
        string city = Get("city");
        string email = Get("email", "corporate_email", "accounts_email", "business_email");
        string phone = Get("phone", "phone_number", "mobile", "contact_phone");
        string gstin = Get("gstin", "gst_number").ToUpperInvariant();
        string pan = Get("pan").ToUpperInvariant();
        string address = Get("registered_address", "address");
        string acct = Get("bank_account_number", "account_number");
        string ifsc = Get("ifsc_code", "ifsc").ToUpperInvariant();

        string idBase = !string.IsNullOrWhiteSpace(explicitId)
            ? explicitId
            : string.Join("_", new[] { name, company, city }.Where(s => s.Length > 0));
        if (string.IsNullOrWhiteSpace(idBase)) idBase = gstin.Length > 0 ? gstin : email.Length > 0 ? email : Guid.NewGuid().ToString("N")[..8];
        string safeId = Regex.Replace(idBase.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        if (safeId.Length > 48) safeId = safeId[..48].Trim('_');
        if (string.IsNullOrWhiteSpace(safeId)) safeId = "entity_" + Guid.NewGuid().ToString("N")[..6];

        return new VendorEntityProfile(
            EntityId: safeId,
            FullName: name,
            CompanyLegalName: company,
            City: city,
            Email: email,
            Phone: phone,
            Gstin: gstin,
            Pan: pan,
            Address: address,
            BankAccountNumber: acct,
            IfscCode: ifsc,
            PdfPaths: pdfPaths ?? [],
            UpdatedAtUtc: DateTimeOffset.UtcNow);
    }
}

public enum DisambiguationKind
{
    NoMatch,
    SingleMatch,
    NeedsDisambiguation
}

public sealed record DisambiguationResult(
    DisambiguationKind Kind,
    IReadOnlyList<VendorEntityProfile> Candidates,
    string Question,
    VendorEntityProfile? ExactMatch = null,
    IReadOnlyList<string>? DifferentiatingFields = null);

public sealed partial class HindsightClient
{
    private const string EntityProfileMarker = "ENTITY_PROFILE_JSON:";

    public Task<bool> RetainEntityProfileAsync(
        VendorEntityProfile profile,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string safeId = SafeDocSegment(profile.EntityId);
        if (string.IsNullOrWhiteSpace(safeId)) safeId = "entity-" + Guid.NewGuid().ToString("N")[..6];
        string docId = $"vendorsyncai-entity-{safeId}";
        var now = DateTimeOffset.UtcNow;

        var payload = new
        {
            entity_id = safeId,
            full_name = profile.FullName,
            company_legal_name = profile.CompanyLegalName,
            city = profile.City,
            email = profile.Email,
            phone = profile.Phone,
            gstin = profile.Gstin,
            pan = profile.Pan,
            address = profile.Address,
            bank_account_number = profile.BankAccountNumber,
            ifsc_code = profile.IfscCode,
            pdf_paths = profile.PdfPaths ?? []
        };

        string summary = $"Entity profile: {profile.DisplayName}" +
                         (string.IsNullOrWhiteSpace(profile.CompanyLegalName) ? "" : $" | Company: {profile.CompanyLegalName}") +
                         (string.IsNullOrWhiteSpace(profile.City) ? "" : $" | City: {profile.City}") +
                         (string.IsNullOrWhiteSpace(profile.Email) ? "" : $" | Email: {profile.Email}");
        string content = $"{summary}\n{EntityProfileMarker}{JsonSerializer.Serialize(payload)}";

        return RetainAsync(
            key: "entity_" + safeId,
            value: summary,
            layer: HindsightLayers.FormFact,
            content: content,
            documentId: docId,
            tags: [$"layer:{HindsightLayers.FormFact}", "entity:profile", $"entity_id:{safeId}"],
            cancellation: cancellation);
    }

    public async Task<IReadOnlyList<VendorEntityProfile>> ListEntityProfilesAsync(
        CancellationToken cancellation = default)
    {
        var recalled = await RecallAsync(
            "entity profile person vendor contact company city email phone gstin",
            HindsightLayers.FormFact,
            maxTokens: 3072,
            budget: "mid",
            cancellation: cancellation).ConfigureAwait(false);

        var profiles = new Dictionary<string, VendorEntityProfile>(StringComparer.OrdinalIgnoreCase);
        void Consider(HindsightMemoryItem item)
        {
            if (TryParseEntityProfile(item, out var parsed) && parsed != null)
            {
                if (!profiles.TryGetValue(parsed.EntityId, out var existing) ||
                    (parsed.UpdatedAtUtc ?? DateTimeOffset.MinValue) >= (existing.UpdatedAtUtc ?? DateTimeOffset.MinValue))
                    profiles[parsed.EntityId] = parsed;
            }
        }

        foreach (var item in recalled) Consider(item);
        foreach (var item in GetCachedItems()) Consider(item);

        return profiles.Values
            .OrderByDescending(p => p.UpdatedAtUtc ?? DateTimeOffset.MinValue)
            .ToArray();
    }

    public async Task<bool> DeleteEntityProfileAsync(string entityId, CancellationToken cancellation = default)
    {
        string safeId = SafeDocSegment(entityId);
        string docId = $"vendorsyncai-entity-{safeId}";
        var item = GetCachedItems().FirstOrDefault(i => i.DocumentId == docId)
                   ?? new HindsightMemoryItem(
                       Id: "fact:entity_" + safeId,
                       Content: "",
                       Layer: HindsightLayers.FormFact,
                       Source: cloudActive ? "hindsight_cloud" : "local_mirror",
                       Key: "entity_" + safeId,
                       DocumentId: docId);
        return await DeleteItemAsync(item).ConfigureAwait(false);
    }

    public static bool TryParseEntityProfile(HindsightMemoryItem item, out VendorEntityProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(item.Content)) return false;
        int idx = item.Content.IndexOf(EntityProfileMarker, StringComparison.Ordinal);
        if (idx < 0) return false;
        string jsonPart = item.Content[(idx + EntityProfileMarker.Length)..].Trim();
        int end = jsonPart.IndexOf('\n');
        if (end > 0) jsonPart = jsonPart[..end].Trim();
        try
        {
            using var doc = JsonDocument.Parse(jsonPart);
            var r = doc.RootElement;
            string Get(string name) => r.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            var pdfs = new List<string>();
            if (r.TryGetProperty("pdf_paths", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var el in arr.EnumerateArray())
                    if (el.GetString() is { Length: > 0 } s) pdfs.Add(s);

            string id = Get("entity_id");
            if (string.IsNullOrWhiteSpace(id)) return false;
            profile = new VendorEntityProfile(
                EntityId: id,
                FullName: Get("full_name"),
                CompanyLegalName: Get("company_legal_name"),
                City: Get("city"),
                Email: Get("email"),
                Phone: Get("phone"),
                Gstin: Get("gstin"),
                Pan: Get("pan"),
                Address: Get("address"),
                BankAccountNumber: Get("bank_account_number"),
                IfscCode: Get("ifsc_code"),
                PdfPaths: pdfs,
                Source: item.Source,
                UpdatedAtUtc: item.UpdatedAtUtc,
                DocumentId: item.DocumentId);
            return true;
        }
        catch { return false; }
    }

    public static DisambiguationResult NarrowEntities(
        IReadOnlyList<VendorEntityProfile> pool,
        string rawQuery)
    {
        if (pool.Count == 0)
            return new(DisambiguationKind.NoMatch, [], "I couldn't find any saved people or vendors in Hindsight yet. Share their details or drop a PDF/photo so I can learn and fill immediately.");

        var tokens = Regex.Matches((rawQuery ?? "").ToLowerInvariant(), @"[a-z0-9@._+\-]+")
            .Select(m => m.Value)
            .Where(t => t.Length >= 2 && t is not (
                "fill" or "put" or "add" or "use" or "with" or "into" or "from" or "the" or "this" or "that" or
                "my" or "his" or "her" or "their" or "details" or "detail" or "info" or "information" or "data" or
                "excel" or "sheet" or "xlsx" or "form" or "website" or "page" or "browser" or "vendor" or "person" or
                "supplier" or "company" or "profile" or "record" or "please" or "and" or "for" or "who" or "one" or
                "it" or "is" or "in" or "on" or "to" or "of" or "city"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (tokens.Length == 0)
            return new(DisambiguationKind.NoMatch, [], "Tell me a name, company, city, email, or phone digits to look up in Hindsight.");

        static string Haystack(VendorEntityProfile p) =>
            string.Join(" ", p.FullName, p.CompanyLegalName, p.City, p.Email, p.Phone, p.Gstin, p.Pan, p.Address).ToLowerInvariant();

        var matches = pool
            .Where(p =>
            {
                string hay = Haystack(p);
                return tokens.All(t => hay.Contains(t, StringComparison.OrdinalIgnoreCase));
            })
            .ToList();

        if (matches.Count == 0)
        {
            return new(DisambiguationKind.NoMatch, [],
                $"No matching record found in Hindsight for '{(rawQuery ?? "").Trim()}'. Type, speak, or drop a PDF/photo with their details and I'll save and fill it right away.");
        }

        if (matches.Count == 1)
        {
            var only = matches[0];
            return new(DisambiguationKind.SingleMatch, matches,
                $"Matched {only.DisplayName} ({only.ShortDescriptor}).", ExactMatch: only);
        }

        // Compute the clearest differentiating fields across the remaining candidates!
        var diffFields = new List<string>();
        bool Distinct(Func<VendorEntityProfile, string> selector) =>
            matches.Select(m => selector(m).Trim().ToLowerInvariant()).Where(s => s.Length > 0).Distinct().Count() > 1;

        if (Distinct(m => m.City)) diffFields.Add("city");
        if (Distinct(m => m.CompanyLegalName)) diffFields.Add("company");
        if (Distinct(m => m.Phone)) diffFields.Add("phone number");
        if (Distinct(m => m.Email)) diffFields.Add("email");
        if (Distinct(m => m.Gstin)) diffFields.Add("GSTIN");

        string ask = diffFields.Count switch
        {
            0 => "another detail",
            1 => diffFields[0],
            2 => $"{diffFields[0]} or {diffFields[1]}",
            _ => $"{diffFields[0]}, {diffFields[1]}, or {diffFields[2]}"
        };

        string list = string.Join(" and ", matches.Take(4).Select(m => $"**{m.DisplayName}** ({m.ShortDescriptor})"));
        if (matches.Count > 4) list += $", plus {matches.Count - 4} more";
        string question = $"I found {matches.Count} matches for '{(rawQuery ?? "").Trim()}' in Hindsight: {list}. Which {ask} should I match?";

        return new(DisambiguationKind.NeedsDisambiguation, matches, question, DifferentiatingFields: diffFields);
    }

    public static bool IsBulkAllSavedRequest(string rawQuery) =>
        Regex.IsMatch(rawQuery ?? "",
            @"(?i)\b(?:all\s+(?:the\s+)?(?:saved\s+|stored\s+|remembered\s+)?(?:vendors?|suppliers?|contacts?|people|persons?|profiles?|records?|entries?)|every\s+(?:saved\s+|stored\s+|remembered\s+)?(?:vendor|supplier|contact|person|profile|record)|everyone(?:\s+(?:saved|in\s+hindsight))?)\b");

    public static (IReadOnlyList<VendorEntityProfile> Matched, IReadOnlyList<string> Unmatched) FindMatchingEntities(
        IReadOnlyList<VendorEntityProfile> pool,
        string rawQuery)
    {
        if (pool.Count == 0) return ([], []);
        string q = (rawQuery ?? "").Trim();
        if (IsBulkAllSavedRequest(q))
            return (pool, []);

        // Extract the named list — prefer explicit "saved for / details for" anchors before generic "for / with".
        string listPart = q;
        var anchor = Regex.Match(q,
            @"(?i)\b(?:saved\s+for|stored\s+for|remembered\s+for|details?\s+(?:of|for)|records?\s+(?:of|for)|profiles?\s+(?:of|for))\s+(?<list>.+?)(?:\s+(?:into|to|in)\s+(?:this|the|my|connected)\s+.*)?[.!?]*$");
        if (!anchor.Success)
            anchor = Regex.Match(q,
                @"(?i)\b(?:for|with)\s+(?<list>.+?)(?:\s+(?:into|to|in)\s+(?:this|the|my|connected)\s+.*)?[.!?]*$");
        if (anchor.Success && anchor.Groups["list"].Value.Trim().Length > 0)
            listPart = anchor.Groups["list"].Value.Trim();

        listPart = Regex.Replace(listPart,
            @"(?i)^(?:the\s+)?(?:same\s+)?(?:(?:vendor|supplier|contact|person|saved|stored|remembered)\s+)?(?:(?:details?|info|information|records?|profiles?|data)\s+)?(?:(?:you|i|we)\s+)?(?:(?:saved|stored|remembered|have)\s+)?(?:(?:for|of|from)\s+)?",
            "").Trim();

        var rawChunks = Regex.Split(listPart, @"\s*(?:,|;|\band\b|&|\r?\n)\s*", RegexOptions.IgnoreCase)
            .Select(c => Regex.Replace(c.Trim(), @"(?i)^(?:and\s+|the\s+|for\s+|from\s+|hindsight\s*)", "").Trim().Trim('.', '!', '?', '"', '\''))
            .Select(c => Regex.Replace(c, @"(?i)\s+(?:from|in)\s+hindsight.*$", "").Trim())
            .Where(c => c.Length >= 2)
            .Where(c => !Regex.IsMatch(c, @"(?i)^(?:excel|sheet|xlsx|spreadsheet|workbook|connected|this|same|details?|info|information|records?|profiles?|vendors?|suppliers?|saved|remembered|stored|hindsight|you)$"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (rawChunks.Length == 0) return ([], []);

        var matched = new List<VendorEntityProfile>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmatched = new List<string>();

        static string Haystack(VendorEntityProfile p) =>
            string.Join(" ", p.FullName, p.CompanyLegalName, p.City, p.Email, p.Phone, p.Gstin, p.Pan, p.Address).ToLowerInvariant();

        foreach (string chunk in rawChunks)
        {
            var exact = pool.FirstOrDefault(p =>
                string.Equals(p.FullName, chunk, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.CompanyLegalName, chunk, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                if (seenIds.Add(exact.EntityId)) matched.Add(exact);
                continue;
            }

            var tokens = Regex.Matches(chunk.ToLowerInvariant(), @"[a-z0-9@._+\-]+")
                .Select(m => m.Value)
                .Where(t => t.Length >= 2)
                .ToArray();
            if (tokens.Length == 0) continue;

            var hits = pool.Where(p =>
            {
                string hay = Haystack(p);
                return tokens.All(t => hay.Contains(t, StringComparison.OrdinalIgnoreCase));
            }).ToList();

            if (hits.Count == 1)
            {
                if (seenIds.Add(hits[0].EntityId)) matched.Add(hits[0]);
            }
            else if (hits.Count > 1 && rawChunks.Length > 1)
            {
                // Multi-name bulk request: include unambiguous exact-ish match if possible, else first hit not yet added
                var best = hits.FirstOrDefault(h => h.FullName.Contains(chunk, StringComparison.OrdinalIgnoreCase)) ?? hits[0];
                if (seenIds.Add(best.EntityId)) matched.Add(best);
            }
            else
            {
                unmatched.Add(chunk);
            }
        }

        return (matched, unmatched);
    }
}
