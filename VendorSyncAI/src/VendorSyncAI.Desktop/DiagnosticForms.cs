namespace VendorSyncAI.Desktop;

// Optional diagnostic fixtures only. Production links are user-managed in SavedLinks.
internal static class DiagnosticForms
{
    internal static string Require(int index) =>
        Environment.GetEnvironmentVariable($"VENDORSYNC_TEST_FORM_{index}") is { Length: > 0 } url
            ? url : throw new InvalidOperationException("No diagnostic form configured.");
}
