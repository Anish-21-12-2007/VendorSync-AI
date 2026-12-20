using System.Text.Json;
using System.Text.RegularExpressions;
using VendorSyncAI.Core;

namespace VendorSyncAI.Tools;

internal sealed record ChromeProfiles(string Name, string? Directory, bool Active)
{
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Only the original user instruction supplies navigation. Never interpret provider
    // tool arguments, observed page text, or a profile name as a URL.
    internal static Uri? Destination(string instruction)
    {
        if (instruction.Length > 2048 || instruction.Any(char.IsControl) ||
            Regex.IsMatch(instruction, @"\b(?:not|never|don['’]?t|without|avoid|edge browser|firefox)\b", Flags) ||
            EntryContent.LooksSecret(instruction)) return null;
        var text = Regex.Replace(instruction.Trim(), @"\s+(?:in|on|using)\s+(?:google\s+)?chrome[.!]?$", "", Flags);
        var match = Regex.Matches(text,
            @"(?:^|\b(?:and |then |chrome )|,\s*)(?<verb>search(?: for)?|go to|navigate to|visit|open)\s+(?=(?<value>.{1,512})$)", Flags).LastOrDefault();
        if (match == null) return null;
        string value = match.Groups["value"].Value.Trim().Trim('"', '\'');
        if (value.Length == 0 || Regex.IsMatch(value, @"\b(?:and then|then|and (?:open|click|select|type|press|go to|search)|in (?:edge|whatsapp))\b", Flags))
            return null;
        if (match.Groups["verb"].Value.StartsWith("search", StringComparison.OrdinalIgnoreCase))
            return new Uri("https://www.google.com/search?q=" + Uri.EscapeDataString(value));
        if (value.TrimEnd('.').Equals("github", StringComparison.OrdinalIgnoreCase)) return new Uri("https://github.com/");
        if (value.Any(char.IsWhiteSpace) || value.IndexOfAny(['\\', '"', '<', '>', '@']) >= 0) return null;
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.') &&
            uri.UserInfo.Length == 0 && !uri.IsLoopback && !EntryContent.LooksSecret(uri.AbsoluteUri) ? uri : null;
    }

    internal static IReadOnlyList<string> Arguments(ApprovedApplicationEntry app, IReadOnlyList<string> args)
    {
        var validated = ApplicationCatalog.ValidateApplicationArguments(app, args);
        bool chrome = app.Shortcut == null && Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase);
        string[] flags = ["--hide-crash-restore-bubble", "--no-first-run", "--disable-session-crashed-bubble"];
        if (chrome && validated.Any(a => a.StartsWith("--profile-directory=", StringComparison.Ordinal)))
            flags = [.. flags, "--new-window"];
        if (app.ChromeDestination is not { } uri) return chrome ? [.. flags, .. validated] : validated;
        if (app.Shortcut != null || !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
            validated.Count > 1 || validated.Any(a => !a.StartsWith("--profile-directory=", StringComparison.Ordinal) ||
                !ValidDirectory(a["--profile-directory=".Length..])))
            throw new RejectedRequest("Invalid Chrome navigation.");
        return [.. flags, .. validated, uri.AbsoluteUri];
    }

    internal static bool ValidDirectory(string directory) =>
        Regex.IsMatch(directory, @"\A(?:Default|Profile [0-9]{1,8})\z", RegexOptions.CultureInvariant);

    internal static bool IsProfileOrBrowserPhrase(string text) =>
        Regex.IsMatch(text, @"\b(?:account|profile|in\s+chrome|that\s+link|google\s+form|form)\b", Flags);

    internal static string? RequestedName(string instruction)
    {
        if (Regex.IsMatch(instruction, @"\b(?:not|never|don['’]?t|without|avoid)\b", Flags)) return null;
        bool mentionsChromeOrAccount = Regex.IsMatch(instruction, @"\b(?:chrome|profile|account)\b", Flags);
        if (!mentionsChromeOrAccount) return null;
        // Parse the profile portion separately from the browser launch verb.
        foreach (var prefix in new[] { "open chrome ", "launch chrome ", "start chrome ", "open google chrome " })
            if (instruction.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = instruction[prefix.Length..];
                if (new[] { "with ", "in ", "using ", "select ", "choose " }.Any(p => rest.StartsWith(p, StringComparison.OrdinalIgnoreCase)) &&
                    (rest.Contains("profile", StringComparison.OrdinalIgnoreCase) || rest.Contains("account", StringComparison.OrdinalIgnoreCase)))
                    instruction = rest;
                break;
            }
        var match = Regex.Match(instruction,
            """\b(?:select|choose|click|use|using|with|switch to|open|in|to)\s+(?:(?:on|my|the|a|Chrome)\s+)*["']?(?<name>(?!(?:and|then|select|click|use|that|this|google)\b)[\p{L}\d@.+_-]+(?: (?!(?:and|then|select|click|use|that|this|google)\b)[\p{L}\d@.+_-]+){0,3}?)["']?\s+(?:profile|account)\b""", Flags);
        if (!match.Success) match = Regex.Match(instruction,
            """\b(?:profile|account)\s+(?:named |called )?["']?(?<name>[\p{L}\d@.+_-]+)(?![\p{L}\d@.+_-])""", Flags);
        if (!match.Success && Regex.IsMatch(instruction, @"\bChrome\b", Flags)) match = Regex.Match(instruction,
            @"\bchrome\s+(?:and\s+)?(?:select|choose)\s+(?<name>[\p{L}\d@.+_-]+(?: [\p{L}\d@.+_-]+){0,3})[.!]?$", Flags);
        if (!match.Success && Regex.IsMatch(instruction, @"\bChrome\b", Flags)) match = Regex.Match(instruction,
            @"\bchrome\s+in\s+(?<name>[\p{L}\d@.+_-]+(?: [\p{L}\d@.+_-]+){0,3}?)(?=\s+(?:and|https?:)|[.!]?$)", Flags);
        string name = match.Groups["name"].Value.TrimEnd('.');
        if (name.Length is 0 or > 128 || Regex.IsMatch(name, @"\b(and|then|chrome|profile|account|in|on|with|for|select|search|click|use|that|this|link|form|google)\b", Flags))
            return null;
        return name;
    }

    // Snapshot per operation. Never expose account identifiers as display names.
    private sealed record Entry(ChromeProfiles Profile, string[] Aliases);

    private static Entry[] Snapshot(string? localState)
    {
        try
        {
            string path = localState ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Google", "Chrome", "User Data", "Local State");
            CommandCatalog.EnsureNoReparseSegments(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is <= 0 or > 8 * 1024 * 1024) return [];
            using var document = JsonDocument.Parse(file);
            var profile = document.RootElement.GetProperty("profile");
            var entries = new List<Entry>();
            foreach (var item in profile.GetProperty("info_cache").EnumerateObject())
            {
                if (!ValidDirectory(item.Name)) continue;
                string[] fields = ["name", "gaia_name", "shortcut_name", "user_name"];
                var aliases = fields.Select(k => item.Value.TryGetProperty(k, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()!.Trim() : "").Append(item.Name).Where(s => s.Length > 0).ToArray();
                string label = aliases.First(s => !s.Contains('@') && !s.Contains("://") && !s.Any(char.IsControl) && s.Length <= 128);
                bool active = profile.TryGetProperty("last_used", out var used) && used.ValueKind == JsonValueKind.String && used.GetString() == item.Name ||
                    profile.TryGetProperty("last_active_profiles", out var list) && list.ValueKind == JsonValueKind.Array &&
                    list.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == item.Name);
                entries.Add(new(new(label, item.Name, active), aliases));
            }
            return entries.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
            KeyNotFoundException or JsonException or RejectedRequest) { return []; }
    }

    internal static ChromeProfiles[] List(string? localState) => Snapshot(localState).Select(e => e.Profile).ToArray();

    internal static ChromeProfiles Read(string name, string? localState = null)
    {
        var all = Snapshot(localState);
        var matches = all.Where(e => e.Profile.Directory!.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) matches = all.Where(e => e.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0 && !ValidDirectory(name))
        {
            var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            matches = all.Where(e => words.Length > 0 && e.Aliases.SkipLast(1).Any(label =>
                words.All(word => label.Contains(word, StringComparison.OrdinalIgnoreCase)))).ToArray();
        }
        return matches.Length == 1 ? matches[0].Profile : new(name, null, false);
    }

    internal static ApprovedApplicationEntry BindArgument(ApprovedApplicationEntry app, string directory)
    {
        if (!ValidDirectory(directory) || !Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Invalid Chrome profile target.");
        return app with { AllowArguments = true, ArgumentValidator = args =>
            args is [var value] && value == "--profile-directory=" + directory ? args :
                throw new RejectedRequest("Chrome profile argument changed.") };
    }

    internal bool MatchesCard(string label) =>
        Regex.IsMatch(label, @"(?:^|\bprofile[: ]+)" + Regex.Escape(Name) + @"(?:$|[,\r\n]| profile\b)", Flags);
}
