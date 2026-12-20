using System.Diagnostics;
using VendorSyncAI.Core;

namespace VendorSyncAI.Tools;

public sealed record ChromeProfileResolution(
    string RequestedName,
    string? ProfileDirectory,
    bool Found,
    bool IsActiveInLocalState);

public sealed record ChromeLaunchOutcome(
    string ExecutablePath,
    string? ProfileName,
    string? ProfileDirectory,
    string? NavigatedUrl,
    int? ProcessId);

public static class ChromeLauncher
{
    public static string? DiscoverChromeExecutable()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe")
        ];

        foreach (string candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return CommandCatalog.PinExecutable(candidate).Path;
            }
            catch (RejectedRequest) { }
            catch (IOException) { }
        }
        return null;
    }

    public static ChromeProfileResolution ResolveProfile(string profileName, string? localStatePath = null)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            return new ChromeProfileResolution("", null, false, false);
        var info = ChromeProfiles.Read(profileName.Trim(), localStatePath);
        return new ChromeProfileResolution(
            RequestedName: info.Name,
            ProfileDirectory: info.Directory,
            Found: !string.IsNullOrWhiteSpace(info.Directory),
            IsActiveInLocalState: info.Active);
    }

    public static ChromeLaunchOutcome LaunchVisible(
        string? preferredProfileName,
        string? url = null,
        string? localStatePath = null,
        CancellationToken cancellation = default)
    {
        string exePath = DiscoverChromeExecutable()
            ?? throw new RejectedRequest("Google Chrome (chrome.exe) was not found on this PC.", FailureKind.Capability);
        var pinned = CommandCatalog.PinExecutable(exePath);

        string? resolvedDir = null;
        string? resolvedName = string.IsNullOrWhiteSpace(preferredProfileName) ? null : preferredProfileName.Trim();
        if (resolvedName != null)
        {
            var resolution = ResolveProfile(resolvedName, localStatePath);
            if (!resolution.Found || string.IsNullOrWhiteSpace(resolution.ProfileDirectory) ||
                !ChromeProfiles.ValidDirectory(resolution.ProfileDirectory))
            {
                throw new RejectedRequest("Could not uniquely match the requested Chrome profile in Local State.", FailureKind.Validation);
            }
            resolvedDir = resolution.ProfileDirectory;
        }

        string? validatedUrl = null;
        if (!string.IsNullOrWhiteSpace(url))
            validatedUrl = BrowserAutomationService.ValidateBrowserUri(url).AbsoluteUri;

        var args = new List<string>
        {
            "--hide-crash-restore-bubble",
            "--no-first-run",
            "--disable-session-crashed-bubble"
        };
        // An explicitly supplied Local State belongs to a different user-data root.
        // Resolve and dispatch against the same root, including for isolated checks.
        if (localStatePath != null)
            args.Add("--user-data-dir=" + Path.GetDirectoryName(Path.GetFullPath(localStatePath)));
        if (resolvedDir != null)
            args.Add($"--profile-directory={resolvedDir}");
        if (resolvedDir != null) args.Add("--new-window");
        if (validatedUrl != null)
            args.Add(validatedUrl);

        if (WindowsElevation.IsAdministrator)
        {
            ExplorerLaunch.Open(pinned, args, cancellation);
            return new ChromeLaunchOutcome(pinned.Path, resolvedName, resolvedDir, validatedUrl, null);
        }

        var psi = new ProcessStartInfo(pinned.Path)
        {
            WorkingDirectory = Path.GetDirectoryName(pinned.Path)!,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new RejectedRequest("Failed to start Google Chrome.", FailureKind.Execution);

        int? pid = null;
        try { pid = proc.Id; } catch { }
        return new ChromeLaunchOutcome(pinned.Path, resolvedName, resolvedDir, validatedUrl, pid);
    }
}
