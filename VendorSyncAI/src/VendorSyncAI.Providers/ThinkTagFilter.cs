using System.Text.RegularExpressions;

namespace VendorSyncAI.Providers;

public static partial class ThinkTagFilter
{
    [GeneratedRegex(@"(?is)<think>.*?</think>", RegexOptions.CultureInvariant)]
    private static partial Regex ClosedThinkBlock();

    public static string Strip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string stripped = ClosedThinkBlock().Replace(text, "");
        int unclosed = stripped.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosed >= 0)
            stripped = stripped[..unclosed];
        return stripped.Trim();
    }
}
