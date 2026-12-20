using System.Text.RegularExpressions;
using VendorSyncAI.Storage;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal static class FormAnswerParser
{
    // Split on answer cues, not commas. Project descriptions and checkbox values can contain commas.
    private const string Cues = """
        (?<full_name>my\s+(?:full\s+)?name\s+is|call\s+me|i(?:\s+am|'m)(?!\s+(?:currently|studying|pursuing|working|in|from|at|a|an)\b))
      | (?<institution>(?:educational\s+)?institution(?:\s+name)?|(?:i\s+)?(?:study|studying|enrolled)\s+(?:at|in)|(?:educational\s+)?(?:institution|college|university)(?:\s+name)?(?=\s*(?:is\b|[:=]|-)))
      | (?<registration_number>(?:reg(?:istration)?\.?|roll)\s*(?:no\.?|number|num|\#|id))
      | (?<date_of_birth>date\s+of\s+birth|d\.?o\.?b\.?|born\s+on)
      | (?<degree_specialization>degree(?:\s+and\s+(?:department|specialization))?|education|course|pursuing|studying)
      | (?<academic_year>(?:i(?:\s+am|'m)\s+)?in(?:\s+my)?(?=\s+(?:\d(?:st|nd|rd|th)?|first|second|third|fourth)\s+year)|academic\s+year|year\s+of\s+study|year(?=\s*(?:is\b|[:=]|\d)))
      | (?<project_description>(?:(?<=^)|(?<=,\s)|(?<=and\s)|(?<=my\s)|(?<=\n))project(?:\s+(?:description|details|name))?|project(?:\s+(?:description|details|name))?(?=\s*(?:is\b|[:=–-]))|working\s+on)
      | (?<email>(?:contact\s+|official\s+)?email(?:\s+address)?)
      | (?<phone>(?:mobile|phone)(?:\s+number)?)
      | (?<full_name>(?:full\s+)?name(?=\s*[:=]))
      """;

    internal static Dictionary<string, string> Extract(string text, IReadOnlyList<AutopilotFormField> fields)
    {
        var answers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var labels = fields.Select(f => f.Label).Where(l => l.Length is > 0 and <= 256)
            .OrderByDescending(l => l.Length).Select(Regex.Escape).ToArray();
        string literal = labels.Length == 0 ? "" : @"(?<label>" + string.Join("|", labels) + @")(?=\s*[:=])|";
        var pattern = new Regex(
            @"(?<![\w@])(?:\d+[.)]\s*)?(?:my\s+)?(?:" + literal + Cues + @")(?!\w)\s*(?:is\b\s*)?(?:[:=–-]\s*)?",
            RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        var matches = pattern.Matches(text);
        for (int i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            string key = match.Groups["label"].Success
                ? HindsightClient.CanonicalizeFieldKey(match.Groups["label"].Value)
                : pattern.GetGroupNames().First(n => n != "0" && match.Groups[n].Success);
            int end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
            string answer = text[(match.Index + match.Length)..end].Trim().TrimEnd(',', ';', '.', '!');
            if (i + 1 < matches.Count)
                answer = Regex.Replace(answer, @"(?i)(?:\s+(?:and|also|my|i|am|i'm|currently|with))+\s*$", "").TrimEnd(',', ';', '.', ' ');
            if (key is "full_name" or "degree_specialization" or "academic_year")
            {
                var at = Regex.Match(answer, @"(?i)\s+(?:at|from)\s+(?<school>.+)$");
                if (at.Success)
                {
                    answers["institution"] = at.Groups["school"].Value;
                    answer = answer[..at.Index];
                }
            }
            if (!string.IsNullOrWhiteSpace(answer) && key.Length != 0) answers[key] = answer;
        }
        var facts = ConversationFacts.Parse(text);
        if (facts.Name != null) answers["full_name"] = facts.Name;
        else if (answers.TryGetValue("full_name", out var candidate) && facts.Values.ContainsKey("self_description") &&
                 (!ConversationFacts.IsName(candidate) || !char.IsUpper(candidate[0]) || answers.Count == 1)) answers.Remove("full_name");
        return answers;
    }
}
