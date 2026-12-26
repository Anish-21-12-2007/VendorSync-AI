using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace VendorSyncAI.Storage;

public enum ComplianceSeverity
{
    Verified,
    Warning,
    HighRisk
}

public sealed record ComplianceFinding(
    ComplianceSeverity Severity,
    string Code,
    string Title,
    string Detail,
    string FieldKey,
    string? PriorSource = null,
    bool RequiresAcknowledgement = false);

public sealed record ComplianceReport(
    IReadOnlyList<ComplianceFinding> Findings,
    bool HasHighRisk,
    bool HasWarning,
    string SummaryText);

public sealed record PdfExtractionResult(
    string FileName,
    string FilePath,
    string DocumentKind,
    string RawText,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<ComplianceFinding> Findings);

public static partial class ComplianceGuard
{
    private static readonly Dictionary<string, string> GstStateCodes = new(StringComparer.Ordinal)
    {
        ["01"] = "Jammu & Kashmir", ["02"] = "Himachal Pradesh", ["03"] = "Punjab",
        ["04"] = "Chandigarh", ["05"] = "Uttarakhand", ["06"] = "Haryana",
        ["07"] = "Delhi", ["08"] = "Rajasthan", ["09"] = "Uttar Pradesh",
        ["10"] = "Bihar", ["11"] = "Sikkim", ["12"] = "Arunachal Pradesh",
        ["13"] = "Nagaland", ["14"] = "Manipur", ["15"] = "Mizoram",
        ["16"] = "Tripura", ["17"] = "Meghalaya", ["18"] = "Assam",
        ["19"] = "West Bengal", ["20"] = "Jharkhand", ["21"] = "Odisha",
        ["22"] = "Chhattisgarh", ["23"] = "Madhya Pradesh", ["24"] = "Gujarat",
        ["25"] = "Daman & Diu", ["26"] = "Dadra & Nagar Haveli and Daman & Diu",
        ["27"] = "Maharashtra", ["28"] = "Andhra Pradesh (old)", ["29"] = "Karnataka",
        ["30"] = "Goa", ["31"] = "Lakshadweep", ["32"] = "Kerala",
        ["33"] = "Tamil Nadu", ["34"] = "Puducherry", ["35"] = "Andaman & Nicobar Islands",
        ["36"] = "Telangana", ["37"] = "Andhra Pradesh", ["38"] = "Ladakh",
        ["97"] = "Other Territory"
    };

    private static readonly HashSet<string> HighRiskChangeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "bank_account_number", "ifsc_code", "gstin", "pan"
    };

    public static string? LookupGstState(string? gstin)
    {
        if (string.IsNullOrWhiteSpace(gstin) || gstin.Trim().Length < 2) return null;
        return GstStateCodes.TryGetValue(gstin.Trim()[..2], out var name) ? name : null;
    }

    public static bool IsValidGstin(string? value) =>
        !string.IsNullOrWhiteSpace(value) && GstinRegex().IsMatch(value.Trim());

    public static bool IsValidPan(string? value) =>
        !string.IsNullOrWhiteSpace(value) && PanRegex().IsMatch(value.Trim());

    public static bool IsValidEin(string? value) =>
        !string.IsNullOrWhiteSpace(value) && EinRegex().IsMatch(value.Trim());

    public static bool IsValidIfsc(string? value) =>
        !string.IsNullOrWhiteSpace(value) && IfscRegex().IsMatch(value.Trim());

    public static string MaskSensitiveValue(string key, string value)
    {
        string clean = (value ?? "").Trim();
        if (clean.Length == 0) return "(empty)";
        return key.ToLowerInvariant() switch
        {
            "bank_account_number" when clean.Length > 6 =>
                clean[..2] + new string('•', Math.Min(6, clean.Length - 6)) + clean[^4..],
            "bank_account_number" when clean.Length > 4 =>
                new string('•', clean.Length - 4) + clean[^4..],
            "ifsc_code" when clean.Length >= 8 =>
                clean[..5] + "•••" + clean[^3..],
            "gstin" when clean.Length == 15 =>
                clean[..4] + "•••••••" + clean[^4..],
            "pan" when clean.Length == 10 =>
                clean[..2] + "•••••" + clean[^3..],
            _ when clean.Length > 10 => clean[..3] + "•••" + clean[^3..],
            _ => clean
        };
    }

    public static ComplianceReport Evaluate(
        IReadOnlyDictionary<string, string> incoming,
        IReadOnlyList<HindsightMemoryItem> verifiedHistory,
        bool coldRun = false)
    {
        var findings = new List<ComplianceFinding>();

        // 1. GSTIN format + state code
        incoming.TryGetValue("gstin", out string? rawGstin);
        string gstin = (rawGstin ?? "").Trim();
        if (gstin.Length > 0)
        {
            if (!IsValidGstin(gstin))
            {
                string hint = gstin.Any(char.IsWhiteSpace)
                    ? "Remove spaces from GSTIN."
                    : gstin != gstin.ToUpperInvariant()
                        ? "GSTIN must be uppercase (15 characters)."
                        : "Expected 15-character GSTIN format, e.g. 36AABCV4821K1Z5.";
                findings.Add(new ComplianceFinding(
                    ComplianceSeverity.Warning,
                    "gstin_format",
                    "GSTIN format issue",
                    $"{MaskSensitiveValue("gstin", gstin)} failed format validation. {hint}",
                    "gstin"));
            }
            else
            {
                string? state = LookupGstState(gstin);
                findings.Add(new ComplianceFinding(
                    ComplianceSeverity.Verified,
                    "gstin_valid",
                    state != null ? $"GSTIN verified · {gstin[..2]} ({state})" : "GSTIN format verified",
                    $"Valid 15-character GSTIN structure registered under state code {gstin[..2]}" + (state != null ? $" ({state})." : "."),
                    "gstin"));
            }
        }

        // 2. GSTIN <-> PAN consistency check
        incoming.TryGetValue("pan", out string? rawPan);
        string pan = (rawPan ?? "").Trim();
        if (pan.Length > 0)
        {
            if (IsValidPan(pan))
            {
                if (IsValidGstin(gstin))
                {
                    string embeddedPan = gstin.Substring(2, 10);
                    if (string.Equals(embeddedPan, pan, StringComparison.OrdinalIgnoreCase))
                    {
                        string? state = LookupGstState(gstin);
                        findings.Add(new ComplianceFinding(
                            ComplianceSeverity.Verified,
                            "gstin_pan_match",
                            "GSTIN ↔ PAN match verified",
                            $"GSTIN characters 3–12 ({MaskSensitiveValue("pan", embeddedPan)}) match supplier PAN" + (state != null ? $" · State {gstin[..2]} ({state})." : "."),
                            "pan"));
                    }
                    else
                    {
                        findings.Add(new ComplianceFinding(
                            ComplianceSeverity.HighRisk,
                            "gstin_pan_mismatch",
                            "HIGH RISK: GSTIN ↔ PAN mismatch",
                            $"GSTIN embeds PAN {MaskSensitiveValue("pan", embeddedPan)}, which does not match entered PAN {MaskSensitiveValue("pan", pan)}. Verify tax registration documents before submitting.",
                            "pan",
                            RequiresAcknowledgement: true));
                    }
                }
            }
            else if (IsValidEin(pan))
            {
                findings.Add(new ComplianceFinding(
                    ComplianceSeverity.Warning,
                    "tax_id_ein",
                    "Non-Indian tax ID (EIN) detected",
                    "PAN/EIN matches a 9-digit EIN pattern; skipping Indian GSTIN↔PAN cross-check.",
                    "pan"));
            }
            else
            {
                findings.Add(new ComplianceFinding(
                    ComplianceSeverity.Warning,
                    "pan_format",
                    "PAN format issue",
                    $"PAN '{MaskSensitiveValue("pan", pan)}' must be 10 uppercase characters (e.g. ABCDE1234F) or a 9-digit EIN.",
                    "pan"));
            }
        }

        // 3. IFSC format check
        incoming.TryGetValue("ifsc_code", out string? rawIfsc);
        string ifsc = (rawIfsc ?? "").Trim();
        if (ifsc.Length > 0)
        {
            if (!IsValidIfsc(ifsc))
            {
                string hint = ifsc.Any(char.IsWhiteSpace)
                    ? "Remove spaces from IFSC."
                    : ifsc.Length == 11 && ifsc[4] != '0'
                        ? "Character 5 must be digit '0'."
                        : ifsc != ifsc.ToUpperInvariant()
                            ? "IFSC must be uppercase."
                            : "Expected ^[A-Z]{4}0[A-Z0-9]{6}$.";
                findings.Add(new ComplianceFinding(
                    ComplianceSeverity.Warning,
                    "ifsc_format",
                    "IFSC format issue",
                    $"IFSC '{MaskSensitiveValue("ifsc_code", ifsc)}' failed validation. {hint}",
                    "ifsc_code"));
            }
            else
            {
                findings.Add(new ComplianceFinding(
                    ComplianceSeverity.Verified,
                    "ifsc_valid",
                    "IFSC format verified",
                    $"Valid 11-character IFSC ({ifsc[..4]} bank prefix, zero at position 5).",
                    "ifsc_code"));
            }
        }

        // 4. Bank account basic check
        incoming.TryGetValue("bank_account_number", out string? rawAcct);
        string acct = (rawAcct ?? "").Trim();
        if (acct.Length > 0 && !BankAcctRegex().IsMatch(acct))
        {
            findings.Add(new ComplianceFinding(
                ComplianceSeverity.Warning,
                "bank_acct_format",
                "Bank account format issue",
                "Bank account number should contain 9 to 18 digits only.",
                "bank_account_number"));
        }

        // 5. Hindsight change / fraud discrepancy alert (skipped during Cold Run!)
        if (!coldRun && verifiedHistory.Count > 0)
        {
            foreach (string key in HighRiskChangeKeys)
            {
                if (!incoming.TryGetValue(key, out string? currentRaw) || string.IsNullOrWhiteSpace(currentRaw))
                    continue;

                string currentNorm = NormalizeComparisonValue(key, currentRaw);
                var prior = verifiedHistory
                    .Where(h => !string.IsNullOrWhiteSpace(h.Value) &&
                                h.Layer is HindsightLayers.FormFact or HindsightLayers.DocumentKnowledge &&
                                string.Equals(HindsightClient.CanonicalizeFieldKey(h.Key ?? ""), key, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(h => h.UpdatedAtUtc ?? DateTimeOffset.MinValue)
                    .FirstOrDefault();

                if (prior == null) continue;
                string priorNorm = NormalizeComparisonValue(key, prior.Value!);
                if (string.Equals(currentNorm, priorNorm, StringComparison.Ordinal)) continue;

                string maskedPrior = MaskSensitiveValue(key, prior.Value!);
                string maskedCurr = MaskSensitiveValue(key, currentRaw);
                string dateText = prior.UpdatedAtUtc is { } dt ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "earlier session";
                string sourceText = prior.Source == "hindsight_cloud" ? "Hindsight Cloud" : "Local Mirror";
                string citation = $"{sourceText} · {prior.DocumentId ?? prior.Key ?? key} ({dateText})";

                bool isBank = key is "bank_account_number" or "ifsc_code";
                string title = isBank
                    ? "HIGH RISK: Bank details changed from previously verified record"
                    : $"HIGH RISK: {key.ToUpperInvariant()} changed from previously verified record";
                string label = key switch
                {
                    "bank_account_number" => "Bank account number",
                    "ifsc_code" => "IFSC code",
                    "gstin" => "GSTIN",
                    "pan" => "PAN",
                    _ => key
                };
                findings.Insert(0, new ComplianceFinding(
                    ComplianceSeverity.HighRisk,
                    $"change_{key}",
                    title,
                    $"{label} changed from {maskedPrior} to {maskedCurr}. Prior verified record: {citation}. Explicit human acknowledgement is required; Submit stays manual.",
                    key,
                    citation,
                    RequiresAcknowledgement: true));
            }
        }

        bool hasHigh = findings.Any(f => f.Severity == ComplianceSeverity.HighRisk);
        bool hasWarn = findings.Any(f => f.Severity == ComplianceSeverity.Warning);
        int verifiedCount = findings.Count(f => f.Severity == ComplianceSeverity.Verified);
        string summary = hasHigh
            ? $"{findings.Count(f => f.Severity == ComplianceSeverity.HighRisk)} HIGH RISK alert(s) · human review required"
            : hasWarn
                ? $"{findings.Count(f => f.Severity == ComplianceSeverity.Warning)} warning(s) · {verifiedCount} verified"
                : verifiedCount > 0
                    ? $"{verifiedCount} compliance check(s) verified"
                    : "No compliance fields checked yet";

        return new ComplianceReport(findings, hasHigh, hasWarn, summary);
    }

    private static string NormalizeComparisonValue(string key, string value) =>
        key is "bank_account_number" or "ifsc_code" or "gstin" or "pan"
            ? Regex.Replace(value.Trim().ToUpperInvariant(), @"\s+", "")
            : value.Trim();

    public static PdfExtractionResult ParseSupplierPdf(
        string filePath,
        IReadOnlyList<HindsightMemoryItem>? verifiedHistory = null)
    {
        string fullPath = Path.GetFullPath(filePath);
        string fileName = Path.GetFileName(fullPath);
        byte[] bytes = File.ReadAllBytes(fullPath);
        string text = ExtractPdfText(bytes);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string lowerName = fileName.ToLowerInvariant();
        string lowerText = text.ToLowerInvariant();
        string docKind = lowerName.Contains("gst") || lowerText.Contains("form gst reg")
            ? "gst_certificate"
            : lowerName.Contains("cheque") || lowerName.Contains("check") || lowerName.Contains("bank") || lowerText.Contains("cancelled cheque")
                ? "bank_letter_or_cancelled_cheque"
                : lowerName.Contains("iso") || lowerText.Contains("iso/iec 27001")
                    ? "iso_certificate"
                    : "unknown";

        if (docKind != "unknown")
            fields[docKind] = fullPath;

        // Legal Name
        var legalMatch = Regex.Match(text, @"(?i)(?:Account\s+Holder\s+Legal\s+Name|Legal\s+Name)\s+([A-Z][A-Za-z0-9 &.,'\-()]{3,80}?)(?:\s+(?:Trade\s+Name|Bank\s+Name|Constitution|Account\s+Number|IFSC|CIN|PAN|Certificate|$))");
        if (!legalMatch.Success)
            legalMatch = Regex.Match(text, @"(?i)(?:Generated\s+for|For)\s+([A-Z][A-Za-z0-9 &.,'\-()]{3,80}?\b(?:Pvt\.?\s*Ltd\.?|Private\s+Limited|Ltd\.?|LLP|Inc\.?|Corp\.?))");
        if (legalMatch.Success)
            fields["company_legal_name"] = legalMatch.Groups[1].Value.Trim();

        // GSTIN
        var gstinMatch = Regex.Match(text, @"\b([0-9]{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9])\b");
        if (gstinMatch.Success)
            fields["gstin"] = gstinMatch.Groups[1].Value.ToUpperInvariant();

        // PAN
        var panMatch = Regex.Match(text, @"(?i)(?:Permanent\s+Account\s+No\.?\s*\(PAN\)|PAN)\s*[:\-]?\s*([A-Z]{5}\d{4}[A-Z])\b");
        if (!panMatch.Success && fields.TryGetValue("gstin", out var g))
            fields["pan"] = g.Substring(2, 10);
        else if (panMatch.Success)
            fields["pan"] = panMatch.Groups[1].Value.ToUpperInvariant();

        // IFSC
        var ifscMatch = Regex.Match(text, @"(?i)IFSC(?:\s+Code)?\s*[:\-]?\s*([A-Z]{4}0[A-Z0-9]{6})\b");
        if (!ifscMatch.Success)
            ifscMatch = Regex.Match(text, @"\b([A-Z]{4}0[A-Z0-9]{6})\b");
        if (ifscMatch.Success)
            fields["ifsc_code"] = ifscMatch.Groups[1].Value.ToUpperInvariant();

        // Bank Account Number
        var acctMatch = Regex.Match(text, @"(?i)(?:A/C\s*No\.?|Account\s+Number)\s*[:\-]?\s*(\d{9,18})\b");
        if (acctMatch.Success)
            fields["bank_account_number"] = acctMatch.Groups[1].Value.Trim();

        // Address
        var addrMatch = Regex.Match(text, @"(?i)Principal\s+Place\s+of\s+Business\s+([A-Za-z0-9 ,./\-#]{10,140}?)(?:\s+(?:City\s*/\s*State|Jurisdiction|Date\s+of|Validity|$))");
        if (addrMatch.Success)
            fields["registered_address"] = Regex.Replace(addrMatch.Groups[1].Value.Trim(), @"\s+", " ").TrimEnd(',');

        // Email / Phone if present
        var emailMatch = Regex.Match(text, @"\b([A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,})\b");
        if (emailMatch.Success) fields["email"] = emailMatch.Groups[1].Value;

        var report = Evaluate(fields, verifiedHistory ?? [], coldRun: false);
        return new PdfExtractionResult(fileName, fullPath, docKind, text, fields, report.Findings);
    }

    public static string ExtractPdfText(byte[] bytes)
    {
        var sb = new StringBuilder();
        byte[] streamToken = "stream"u8.ToArray();
        byte[] endStreamToken = "endstream"u8.ToArray();

        int pos = 0;
        while (pos < bytes.Length)
        {
            int start = IndexOf(bytes, streamToken, pos);
            if (start < 0) break;
            int dataStart = start + streamToken.Length;
            if (dataStart < bytes.Length && bytes[dataStart] == '\r') dataStart++;
            if (dataStart < bytes.Length && bytes[dataStart] == '\n') dataStart++;

            int end = IndexOf(bytes, endStreamToken, dataStart);
            if (end < 0) break;
            int dataEnd = end;
            while (dataEnd > dataStart && (bytes[dataEnd - 1] == '\r' || bytes[dataEnd - 1] == '\n'))
                dataEnd--;

            // Check object header shortly before "stream" for FlateDecode
            int headerStart = Math.Max(0, start - 220);
            string header = Encoding.Latin1.GetString(bytes, headerStart, start - headerStart);
            if (header.Contains("FlateDecode", StringComparison.OrdinalIgnoreCase) && dataEnd > dataStart)
            {
                string? decoded = TryInflate(bytes, dataStart, dataEnd - dataStart);
                if (!string.IsNullOrEmpty(decoded))
                    ExtractPdfStringOperators(decoded, sb);
            }
            pos = end + endStreamToken.Length;
        }

        if (sb.Length == 0)
        {
            // Fallback: scan readable ASCII chunks from uncompressed PDFs
            var run = new StringBuilder();
            foreach (byte b in bytes)
            {
                char c = (char)b;
                if (c is >= ' ' and <= '~' or '\n' or '\r' or '\t')
                {
                    run.Append(c);
                }
                else
                {
                    FlushAsciiRun(run, sb);
                }
            }
            FlushAsciiRun(run, sb);
        }

        string cleaned = Regex.Replace(sb.ToString(), @"[^\w\s\.,:;/@\-\+\(\)&*#]", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return cleaned.Length > 12_000 ? cleaned[..12_000] : cleaned;
    }

    private static void FlushAsciiRun(StringBuilder run, StringBuilder output)
    {
        if (run.Length >= 8)
        {
            string chunk = run.ToString().Trim();
            if (!chunk.StartsWith("%PDF", StringComparison.Ordinal) &&
                !chunk.Contains("endobj", StringComparison.Ordinal) &&
                !chunk.Contains("stream", StringComparison.Ordinal))
                output.AppendLine(chunk);
        }
        run.Clear();
    }

    private static string? TryInflate(byte[] buffer, int offset, int length)
    {
        try
        {
            using var input = new MemoryStream(buffer, offset, length);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return Encoding.Latin1.GetString(output.ToArray());
        }
        catch
        {
            try
            {
                using var input = new MemoryStream(buffer, offset, length);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                deflate.CopyTo(output);
                return Encoding.Latin1.GetString(output.ToArray());
            }
            catch { return null; }
        }
    }

    private static void ExtractPdfStringOperators(string contentStream, StringBuilder sb)
    {
        // Parse PDF literal string operators (...) inside Tj/TJ arrays
        int i = 0;
        while (i < contentStream.Length)
        {
            if (contentStream[i] == '(')
            {
                int depth = 1;
                i++;
                var token = new StringBuilder();
                while (i < contentStream.Length && depth > 0)
                {
                    char c = contentStream[i++];
                    if (c == '\\' && i < contentStream.Length)
                    {
                        char esc = contentStream[i++];
                        token.Append(esc switch
                        {
                            'n' => '\n', 'r' => '\r', 't' => '\t',
                            '(' => '(', ')' => ')', '\\' => '\\',
                            _ => esc
                        });
                    }
                    else if (c == '(') { depth++; token.Append(c); }
                    else if (c == ')') { depth--; if (depth > 0) token.Append(c); }
                    else token.Append(c);
                }
                if (token.Length > 0)
                {
                    sb.Append(token);
                    sb.Append(' ');
                }
            }
            else if (contentStream[i] == '\n' && sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append(' ');
                i++;
            }
            else
            {
                i++;
            }
        }
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        int limit = haystack.Length - needle.Length;
        for (int i = start; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    [GeneratedRegex(@"^[0-9]{2}[A-Z]{5}\d{4}[A-Z][A-Z0-9]Z[A-Z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex GstinRegex();

    [GeneratedRegex(@"^[A-Z]{5}\d{4}[A-Z]$", RegexOptions.CultureInvariant)]
    private static partial Regex PanRegex();

    [GeneratedRegex(@"^\d{2}-?\d{7}$", RegexOptions.CultureInvariant)]
    private static partial Regex EinRegex();

    [GeneratedRegex(@"^[A-Z]{4}0[A-Z0-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex IfscRegex();

    [GeneratedRegex(@"^\d{9,18}$", RegexOptions.CultureInvariant)]
    private static partial Regex BankAcctRegex();
}
