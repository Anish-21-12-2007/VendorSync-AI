using System.Text.RegularExpressions;
using VendorSyncAI.Storage;

namespace VendorSyncAI.Desktop;

// Resolve identity once, after reading all clauses. Explicit introductions take precedence.
internal sealed class ConversationFacts
{
    private static readonly Regex RememberLeadRegex = new(
        @"^(?:(?:please\s+)?(?:remember|memorize|don't forget|do not forget|keep in mind|note|save this(?: fact)?|store this(?: fact)?)(?:\s+that(?:\s*:\s*|\s+)|\s+this\b[^:]{0,60}:\s*|\s*:\s*|\s+))(?<body>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex QuestionStartRegex = new(
        @"^(?:when|how|why|if|whether|what|who|which|where|do|does|did|can|could|should|would|is|are|was|were)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MetaClauseRegex = new(
        @"^(?:reply|respond|answer|say|output|return|print|write)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal string? Name { get; private set; }
    internal Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<string> Preferences { get; } = [];
    internal List<string> Rules { get; } = [];
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
        { "hey", "hi", "hello", "please", "actually", "well", "um", "uh", "okay", "ok", "thanks", "bro", "buddy", "dude", "sir", "assistant", "vendorsyncai", "vendorsync" };

    internal static string Clean(string input)
    {
        var words = input.Trim(' ', '.', ',', '!', '?').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int i = 0, end = words.Length;
        while (i < end && Filler.Contains(words[i].Trim(',', '!'))) i++;
        while (end > i && Filler.Contains(words[end - 1].Trim(',', '!'))) end--;
        return string.Join(" ", words[i..end]).Trim(',', ' ');
    }

    internal static bool IsName(string text)
    {
        var parts = text.Split(' ');
        return !text.Equals("human", StringComparison.OrdinalIgnoreCase) && text.Length >= 2 && parts.Length <= 4 && parts.All(w => w.Length is > 0 and <= 40 &&
            char.IsLetter(w[0]) && w.All(c => char.IsLetter(c) || c is '-' or '’' or '\'') && !Filler.Contains(w)) &&
            parts[0].ToLowerInvariant() is not ("i" or "a" or "an" or "the" or "my" or "what" or "who" or "yes" or "no" or "and" or "not" or "just");
    }

    internal static ConversationFacts Parse(string text)
    {
        var result = new ConversationFacts();
        if (text.Contains('?')) return result;
        string? introduction = null;
        foreach (string sentence in text.Replace("’", "'").Split([". ", ",", ";", "\n", "!"], StringSplitOptions.RemoveEmptyEntries))
        {
            var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int start = 0;
            for (int i = 1; i <= words.Length; i++)
            {
                if (i < words.Length && !(words[i].Equals("and", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Length &&
                    words[i + 1].ToLowerInvariant() is "my" or "i" or "i'm" or "call" or "always" or "never" or "remember")) continue;
                string clause = Clean(string.Join(" ", words[start..i]));
                start = i + 1;
                bool Starts(string prefix) => clause.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                bool explicitRemember = false;
                if (Starts("also ")) clause = clause[5..];
                var rememberLead = RememberLeadRegex.Match(clause);
                if (rememberLead.Success)
                {
                    string body = Clean(rememberLead.Groups["body"].Value);
                    if (body.Length == 0 || QuestionStartRegex.IsMatch(body)) continue;
                    clause = body;
                    explicitRemember = true;
                }
                int split = clause.IndexOf(" is ", StringComparison.OrdinalIgnoreCase);
                if (Starts("my ") && split > 3 && split < 64 && split + 4 < clause.Length)
                {
                    string key = clause[3..split];
                    string value = Clean(clause[(split + 4)..]);
                    if (value.Length == 0) continue;
                    if (key.ToLowerInvariant() is "name" or "full name")
                    {
                        if (IsName(value)) result.Name = value;
                    }
                    else result.Values[HindsightClient.CanonicalizeFieldKey(key)] = value;
                }
                else if (Starts("call me ") && IsName(Clean(clause[8..]))) result.Name = Clean(clause[8..]);
                else if (Starts("i am ") || Starts("i'm "))
                {
                    string value = Clean(clause[(Starts("i am ") ? 5 : 4)..]);
                    if (value.Length > 0) introduction = value;
                }
                else if (Starts("i prefer ") || Starts("i like ")) result.Preferences.Add(clause);
                else if (Starts("always ") || Starts("never ")) result.Rules.Add(clause);
                else if (Starts("i live in ")) result.Values["city"] = clause[10..];
                else if (Starts("i work at ")) result.Values["employer"] = clause[10..];
                else if (explicitRemember && !MetaClauseRegex.IsMatch(clause))
                {
                    if (split > 0 && split < 64 && split + 4 < clause.Length)
                    {
                        string rawKey = StripLeadingArticle(Clean(clause[..split]));
                        string value = Clean(clause[(split + 4)..]);
                        if (rawKey.Length > 0 && value.Length > 0 && !QuestionStartRegex.IsMatch(rawKey))
                            result.Values[HindsightClient.CanonicalizeFieldKey(rawKey)] = value;
                    }
                    else
                    {
                        int colon = clause.IndexOf(':');
                        if (colon > 0 && colon < 64 && colon + 1 < clause.Length)
                        {
                            string rawKey = StripLeadingArticle(Clean(clause[..colon]));
                            string value = Clean(clause[(colon + 1)..]);
                            if (rawKey.Length > 0 && value.Length > 0 && !MetaClauseRegex.IsMatch(rawKey))
                                result.Values[HindsightClient.CanonicalizeFieldKey(rawKey)] = value;
                        }
                    }
                }
            }
        }
        if (introduction != null)
        {
            if (result.Name == null && IsName(introduction) && introduction.Split(' ').All(w => char.IsUpper(w[0])) &&
                introduction.ToLowerInvariant() is not ("human" or "here" or "fine" or "happy" or "ready"))
                result.Name = introduction;
            else result.Values["self_description"] = introduction;
        }
        return result;
    }

    private static string StripLeadingArticle(string key)
    {
        foreach (var article in new[] { "the ", "our ", "a ", "an " })
            if (key.StartsWith(article, StringComparison.OrdinalIgnoreCase))
                return key[article.Length..].Trim();
        return key;
    }
}
